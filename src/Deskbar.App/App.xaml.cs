using System.Drawing;
using System.IO;
using System.Reactive.Linq;
using System.Windows;
using System.Windows.Interop;
using CSharpFunctionalExtensions;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using Deskbar.Core;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Tasks;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Migration;
using Deskbar.Core.Persistence;
using Deskbar.Core.Time;
using Deskbar.Core.Updates;
using Deskbar.Windows.Activation;
using Deskbar.Windows.Control;
using Deskbar.Windows.Desktops;
using Deskbar.Windows.Diagnostics;
using Deskbar.Windows.Monitoring;
using Deskbar.Windows.Packaging;
using Deskbar.Windows.Recovery;
using Deskbar.Windows.Renaming;
using Deskbar.Windows.Store;

namespace Deskbar.App;

// Composition root. Explicit wiring instead of a DI container -- five objects don't
// justify one, and the construction ORDER documents the architecture.
public partial class App : Application
{
    TaskbarIcon? trayIcon;
    WorkspaceManager? manager;
    // state.json and tasks.json are written by this, off the UI thread (DeferredWrites has why). Static so the crash
    // handler, which is static, can put the last change on the disk before it starts the next copy. Flushed on every
    // way out: ReleaseInstanceMutexes (Exit, update and restart handovers), SessionEnding and the Exit event.
    static Core.Persistence.DeferredWrites? saves;
    // The remote control's listening end (`Deskbar.exe ctl ...` from another process). See
    // ControlCommandLine for the asking end and RemoteControl for the commands.
    ControlPipeServer? controlServer;
    // Control replies that complete a few seconds late, answered by ticket through `proxy-wait` (Deskbar-reports #88, RunPiped).
    readonly Core.Control.LaterReplies laterReplies = new();
    // A late reply's ticket outlives SessionMover.ChecksWithin (15 s), so the answer is always there before it lapses.
    static readonly TimeSpan LaterBudget = TimeSpan.FromSeconds(20);
    // The remote link's host (docs/superpowers/specs/2026-12-07-remote-sessions-design.md); null until built and after ExitApp.
    Deskbar.Hosting.RemoteLinkHost? remoteLink;

    // The stored Claude sign-ins (Deskbar task 6ff7038b, ClaudeAccountSwitch): one object behind the tray's and the bar's
    // "Claude account" submenu and the pipe's `claude-account`, so all three read and write the same store.
    readonly ClaudeAccountSwitch claudeAccounts = new(Path.Combine(AppPaths.NewStateDir, "claude-accounts"), ClickTrace.Write);
    // The link as the hosted-session parts that can name a task picture send through it (PictureCarryingLink).
    Core.Remote.PictureCarryingLink? picturesLink;
    // What the link and the server role read of this app's settings (Deskbar.Hosting.IHostSettings over AppState).
    Remote.WorkspaceHostSettings? hostSettings;

    // A paired server's machine name by its id (TaskSession.Host), for the server chips on task lines, session lines and the
    // bar (Deskbar task 5602b339). The list of servers (task 12bb31f2) names each one from its stored pairing, so the name
    // answers while the link is down and after a restart too. A server no longer paired has no name: its chip says "the
    // server".
    Maybe<string> MachineOf(Guid server) =>
        remoteLink?.Servers.FirstOrDefault(s => s.Id == server) is { Machine: { Length: > 0 } machine }
            ? Maybe.From(machine)
            : Maybe<string>.None;

    // The Claude sessions running on this PC and the memory of all of Claude's processes (server-first placement PR 2):
    // the load report's numbers (the cap counts sessions in a turn instead, ClaudeSessions.SessionsInTurn). The command line, which tells a session from Claude's helper
    // processes, is read from each process itself (ProcessCommandLine, the reader the window list uses).
    static Deskbar.Core.Remote.ClaudeTally ClaudeTallyNow() =>
        Deskbar.Hosting.ClaudeProcessList.Now(pid => Deskbar.Windows.Monitoring.ProcessCommandLine.TryRead((uint)pid));

    // Sessions this PC runs for the paired client (remote sessions step 3, RemoteHosting). Built after claudeSessions,
    // which it reads; the hooks, the pipe and the keeper ask it through lambdas, so it may still be null when they first run.
    Deskbar.Hosting.RemoteHosting? remoteHosting;

    // Open Claude on a session this PC runs for another PC (task ee0bf0c4, TasksWindow.Hosted.cs): the same attached terminal
    // a task's background session gets (ClaudeTaskActions.AttachTo), titled for the other PC, on the desktop in front. The
    // title goes through ClaudeStart.HostedAttachTitle, never raw: wt splits its command line at every ';' (task 153d9ac4).
    void OpenHostedClaude(Core.Remote.HostedLine line, string client)
    {
        if (claudeActions is null || string.IsNullOrEmpty(line.ShortId)) return;
        var agent = new Core.Tasks.ClaudeAgent(line.SessionId ?? line.ShortId, line.ShortId, line.Folder, true, line.Busy, line.Title);
        claudeActions.AttachTo(Core.Tasks.ClaudeStart.HostedAttachTitle(client, line.Title), Maybe<Guid>.None, agent,
            error => MessageBox.Show(error, "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning));
    }

    // Where Open Claude on a session the paired server runs attaches over SSH (remote sessions step 7, Core.Remote.SshAttach):
    // the session's server as the link knows it, and its short id from that server's latest rows. Only a session those rows
    // list as running or starting opens: an ended one would be woken on the server by the attach itself, beside whatever
    // Deskbar does to it, which is the collision ClaudeTaskActions.Open's local branch avoids (task 7e59e27c).
    Result<Core.Remote.SshAttachTarget> HostedAttachTarget(Core.Tasks.TaskSession session) =>
        session.Host.ToResult("This task's Claude session ran on another PC.")
            .Bind(server => Core.Remote.ServerLinks.Find(remoteLink?.Servers ?? [], server)
                .ToResult("This task's Claude session runs on a PC this one is no longer paired with, so Deskbar cannot open it from here."))
            .Bind(server => (hostedStarts?.ShortIdOf(server.Id, session.Id) ?? Maybe<string>.None)
                .ToResult($"{server.Machine} does not list this task's Claude session as running, so there is nothing to attach to.")
                .Bind(shortId => Core.Remote.SshAttach.Target(server, shortId)));

    // Where Run over SSH logs in (Deskbar task 3cd9ec44): the session's server as the link knows it, with no short id and
    // no check that the session runs there, since the command runs in its folder whether or not it does (review: a session
    // that had ended, the usual state once it has asked its question, never got a terminal through HostedAttachTarget).
    Result<Core.Remote.SshAttachTarget> HostedSshTarget(Core.Tasks.TaskSession session) =>
        session.Host.ToResult("This task's Claude session ran on another PC.")
            .Bind(server => Core.Remote.ServerLinks.Find(remoteLink?.Servers ?? [], server)
                .ToResult("This task's Claude session runs on a PC this one is no longer paired with, so Deskbar cannot log in to it from here."))
            .Bind(server => Core.Remote.SshAttach.Target(server, ""));

    // The private bytes under each Claude session on this PC, keyed by its short id (SessionMemory.ByShortId): one read of
    // every process, the command line read only of claude ones. On the pool, from RemoteHosting's memory sample.
    static IReadOnlyDictionary<string, long> SampleSessionMemory()
    {
        var processes = new Deskbar.Windows.Monitoring.ProcessMemory();
        return Core.Tasks.SessionMemory.ByShortId(processes.Sample(), processes.CommandLineOf);
    }

    // The server's load report to its client (server-first placement PR 2). Built with the stats counters it reads, so
    // none in compatibility mode (no counters), where the client shows this PC as not reporting.
    Deskbar.Hosting.HostLoadReporter? hostLoadReporter;
    // Starts this PC sends to the paired server (remote sessions step 3, HostedStarts); built after claudeSessions, asked
    // through a lambda from ClaudeSessions.Start.
    Remote.HostedStarts? hostedStarts;
    Remote.HostedCallRunner? hostedCalls;
    // Comments, stops and ends for sessions the paired server runs (remote sessions step 5, part A).
    Remote.HostedActSender? hostedActs;
    // The copies of hosted sessions' transcripts (remote sessions step 6).
    Remote.HostedTranscripts? hostedTranscripts;
    // "Restart on" another machine, and the Run button on a hosted session's machine (server-first placement PR 3b).
    Remote.SessionMover? sessionMover;
    Remote.RemoteRunSender? remoteRuns;
    // A hosted session's permission questions (plan docs/superpowers/plans/2026-12-11-hosted-permission-cards.md): relayed
    // from this PC when it runs sessions for the paired client, and shown here as copies when this PC is the client.
    Deskbar.Hosting.HostedQuestionRelay? hostedQuestionRelay;
    Remote.HostedQuestionMirror? hostedQuestionMirror;
    // Whether this machine's Claude Code runs the permission hook as measured (ClaudeVersion.SupportsPermissionHook), read
    // once `claude --version` answers: with the setting, whether a hosted session's questions register here (RelaysCards).
    volatile bool permissionHookSupported;
    WindowMonitor? monitor;
    // Flashing taskbar buttons. Held for the process lifetime like `monitor`: it owns a real
    // hwnd registered with the shell, and letting it go would silently stop the notification
    // badges.
    ShellHookAttentionMonitor? attentionMonitor;
    bool compatibilityMode;
    // Windows 10 (WindowsRequirement.Support.WithoutDesktops): compatibility mode from the start, and the desktop service
    // is NoDesktops, so the desktop API is never reached, because Deskbar was never built or tested against Windows 10's.
    // Set in OnStartup.
    bool withoutDesktops;
    ManageWindow? manageWindow; // single instance: a left-click on the tray opens this
    ReportWindow? reportWindow; // single instance too: "Report a problem…" brings an open one forward (ReportProblem)
    HotkeyService? hotkeys;
    WorkspaceSwitchGesture? switcher; // Alt+Tab-style workspace picker (Win+Ctrl+Tab by default)
    Chord boundSwitcher;              // the chord the picker and the hotkey are currently registered on
    QuickFind? quickFind;             // the search box for every window, tab and app (Win+Alt+Space by default)
    TasksBoard? tasksBoard;           // the tasks panel's board, every task (the bar's "All tasks", `tasks-window show`)
    // The tasks panel's app bar beside the bar's (TasksPanel; spec 2026-11-23-tasks-panel-design.md), built with the
    // board; the 1 s timer keeps it (Keep, ReclaimTopmost). Null in compatibility mode, like the bar.
    TasksPanel? tasksPanel;
    TasksPanel? managerPanel;          // the manager's own docked panel, its page (task 71aae045, TasksBoard.DockManager)
    ManagerDock? managerDock;         // the manager's terminal docked inside the tasks panel (task f171bca6)
    // Whether the tasks panel is shown, for the bar's "All tasks" look. The bar is built before the panel (the panel needs
    // the bar's strip notices), so the bar gets this relay at its construction and the panel's Shown is fed into it once
    // the panel exists.
    readonly System.Reactive.Subjects.BehaviorSubject<bool> tasksPanelShown = new(false);
    ValueList<TileJump> boundTileJumps = []; // the tile jumps registered right now, none while nothing is tiled
    Chord boundQuickFind;             // the chord quick find's hotkey is currently registered on
    FloatingBar? floatingBar; // Task 11: created lazily on first show
    // The window list along the top of every screen (ScreenStrips, spec 2026-11-19-screen-strips-design.md): built with
    // the bar, null in compatibility mode, emptied for good by ExitApp before any window closes.
    ScreenStrips? screenStrips;
    // The focus rings' drawing (WindowRings), handed to the bar; disposed by ExitApp so every window's border goes back
    // to Windows' default. Null in compatibility mode, like the bar.
    WindowRings? windowRings;
    Windows.Performance.SystemStats? systemStats; // the stats counters, ONE instance shared by the bar's line and the detached window (one timer for both)
    DetachedStatsWindow? detachedStats; // the stats line detached into its own always-on-top window, created on first use
    bool detachedStatsPinned;           // its hwnd is pinned to every desktop once, after its first show (see ShowDetachedStats)
    TimeTracker? timeTracker; // #53: active time per workspace, in its own file beside state.json
    // The tasks board (docs/superpowers/specs/2026-11-22-tasks-board-design.md): notes and Claude's tasks, each with a
    // status. Built with the time tracker and handed to the remote control.
    Core.Tasks.TaskService? tasks;

    // THE WAKE LEDGER (Deskbar task ec5efb52, section 1 of docs/superpowers/specs/2026-11-29-usage-watch-design.md): every
    // road that starts or wakes a Claude session records why, in wakes.log in the state folder (a week of it). Built in
    // OnStartup beside the tasks board, so its trace follows the trace switch; the roads get its Record.
    Core.Tasks.WakeLog? wakes;
    // The usage log (task 3206e543, Core's UsageLog): every usage and throttling decision in words, `deskbar.cmd usage log`.
    Core.Tasks.UsageLog? usageLog;
    // The goals planner (docs/superpowers/specs/2026-11-22-goals-planner-design.md): weekly and monthly goals the tasks
    // count toward, in goals.json beside tasks.json. Built right after `tasks` and handed to the remote control.
    Core.Goals.GoalService? goals;
    // Window class names kept available on every processor for as long as the app runs (ClassNameSlots.Keep, task
    // c5e9b17f), and the last line it traced, so the trace gets a line only when the outcome changes.
    IDisposable? classNameSlots;
    string? classNameSlotsSaid;
    // Claude Code's live sessions kept in step with the tasks (ClaudeSessions): the `claude agents --json` poll, adoption,
    // the automatic resume and starting a session from a task. Built after the state is loaded; disposed on every way out.
    ClaudeSessions? claudeSessions;
    // Removes the worktrees closed tasks left behind (task f3a15645); built just after claudeSessions.
    WorktreeCleanup? worktreeCleanup;
    // What a click on a task does with its Claude sessions (ClaudeTaskActions, Task 9): going to its session's window,
    // "Start Claude on this", the thread's session list and the pipe's `task go|start|open-session`. Built right after
    // claudeSessions, whose list and starts it uses; disposed with it.
    ClaudeTaskActions? claudeActions;
    // The skills Claude Code lists for each folder (SkillCatalog, task 3a872301): the add box's "/" list, and where a task
    // titled with a project's skill starts. Kept for the app's life; nothing to dispose.
    readonly SkillCatalog skillCatalog = new();
    // Recurring tasks' runs (RecurringRunner, task 0b78269e): the snooze sweep and a comment between runs start them.
    // Built right after claudeActions, whose quiet start it uses; nothing in it to dispose. Null until then, and in the
    // modes that build no Claude actions, where nothing runs.
    RecurringRunner? recurringRunner;
    // The manager session's one click (ManagerActions): the bar's Manager button and the pipe's `task manager`. Built
    // right after claudeActions, whose window it shares; disposed with it.

    // The usage investigator (usage watch step 2, docs/superpowers/specs/2026-11-29-usage-watch-design.md sections 4 to 6):
    // `usage investigate` opens an investigation, a digest and a Sonnet session on a task, stopped once its question is up.
    // Built right after the assistants, disposed with them.
    UsageInvestigationActions? usageInvestigations;

    // The memory investigator (docs/superpowers/specs/2026-12-05-memory-investigator-design.md): a memory trip opens an
    // investigation, a process snapshot and a session on a task, and `memory stop` ends what the guard allows. Built beside
    // usageInvestigations, disposed with it.
    MemoryInvestigationActions? memoryInvestigations;
    Deskbar.Windows.Monitoring.LowMemoryListener? lowMemory; // Windows' low-memory signals, for the memory snapshot

    // A comment wakes its session (plan docs/superpowers/plans/2026-11-24-comment-wakes-session.md): the per-session inbox
    // files under the state folder, which `claude-wait` registers waiters on, and the waker that delivers Petre's comments.
    // The process tree tells it whether a waiter's Claude process still runs (task adccefa9, CommentInbox.Orphans).
    readonly Core.Tasks.CommentInbox commentInbox = new(Path.Combine(AppPaths.NewStateDir, Core.Tasks.CommentInbox.FolderName), () => DateTimeOffset.UtcNow,
        new ProcessTree());

    // The running mark in the inbox folder (task 10b92dfd; set where the control pipe starts), held open until the process
    // ends. Only referenced, never read: the reference keeps the stream from being collected and closed.
    IDisposable? runningMark;

    // Where the hooks (RemoteControl, through TaskSessionCommands.KeepWarm) and ClaudeSessions meet over a keep-warm round
    // (task c7626c04, KeepWarmDesk): one for the process, made here since the pipe is built before the sessions are.
    readonly Core.Tasks.KeepWarmDesk keepWarmDesk = new();
    CommentWaker? commentWaker;
    // The MCP servers' question on a task whose session waits at its start (Deskbar task e0324eb0).
    McpQuestions? mcpQuestions;
    // Dialogs read off a session's screen, asked on the task and answered by a click (Deskbar task bf518019).
    ScreenQuestions? screenQuestions;

    // Allow / Deny from a task's page: the permission questions on show and the slots their answers go through
    // (PermissionDesk), which `claude-permission` registers into, and what keeps it honest (PermissionKeeper).
    internal readonly Core.Tasks.PermissionDesk PermissionDesk = new(Path.Combine(AppPaths.NewStateDir, Core.Tasks.PermissionDesk.FolderName), () => DateTimeOffset.UtcNow);
    Core.Tasks.PermissionKeeper? permissionKeeper;

    // The five-second settle of the questions sessions' dialogs put on tasks (RemoteControl.SettlePrompts, task b310a649).
    IDisposable? promptSettle;
    // The minute's look for comment waiters whose Claude process has gone (task adccefa9).
    IDisposable? orphanSweep;

    // A merged pull request settles the question that asked for the merge (PullRequestWatch, task b7f987b4): it looks at
    // the pull requests linked in waiting questions through `gh` and takes the task off the bar once they are merged or
    // closed, without waiting for the session's `task answered`. Built beside claudeSessions; disposed with it.
    Core.Tasks.PullRequestWatch? pullRequestWatch;
    Core.Tasks.RunningChangeWatch? runningChangeWatch;
    Core.Tasks.DeployRecipeWatch? deployRecipeWatch;
    Core.Tasks.RepoWatchPoll? repoWatchPoll;
    // GitHub's webhook, through the relay, making the repo watch look early (task 4c8b43d7); its subscription to the poll.
    Core.Tasks.CiNewsClient? ciNews;
    IDisposable? ciNewsHeard;
    Core.Tasks.IssueWatchPoll? issueWatchPoll;

    // Tiling (docs/superpowers/specs/2026-11-08-tiling-design.md): the Tiler decides, the surface does the
    // Win32. Both live for the process, both are null in compatibility mode (there are no desktops to tile),
    // and ExitApp disposes the Tiler and then the surface, so the LOCATIONCHANGE hook goes with them.
    Core.Tiling.Tiler? tiler;
    Windows.Tiling.TileSurface? tileSurface;

    // Held for the whole process lifetime, in a FIELD so the GC cannot collect it and quietly
    // release the lock while we are still running. See OnStartup for why it exists.
    System.Threading.Mutex? singleInstance;
    // The same guard under the name 1.x used, held beside singleInstance for the process lifetime. A
    // TaskSpaces 1.x checks only `Local\TaskSpaces.SingleInstance`, so without this a 1.x started while
    // Deskbar runs would see nobody and put a second bar on screen. Holding a handle is enough for that:
    // 1.x decides on whether the mutex already EXISTED, not on who owns it. Released wherever
    // singleInstance is (ReleaseInstanceMutexes).
    System.Threading.Mutex? legacyInstance;
    // Whether this process created the old-name mutex and so owns it. False means something else
    // already held `Local\TaskSpaces.SingleInstance` when this copy took the new name, which, since
    // every 2.x holds the new name too, is a TaskSpaces 1.x still running. The rename migration reads
    // it; ReleaseInstanceMutexes reads it because releasing a mutex this thread does not own throws.
    bool legacyInstanceOwned;
    IVirtualDesktopService? desktops; // Task 11 fix round 4: promoted from a local so PinOwnWindow (below) can reach it from the tray/hover callbacks, not just OnStartup
    bool floatingBarPinned; // Task 11 fix round 4: pin the bar's real hwnd to all desktops exactly once (see PinFloatingBar)
    BarStandIn? standIn;    // #173: the window that owns the taskbar button while the bar is minimized
    nint barHandle;         // #173: the bar's hwnd, kept because the pin now happens after each Show
    (string Label, Action Open)? pendingUpdate; // #173: held so rebuilding the tray menu cannot drop the update item

    // --- check for updates (#71) ------------------------------------------------------
    //
    // Petre: "tell the user a new version exists and offer a link to the new file", with ground
    // rules that decide the whole shape of this: check on startup and daily, fail silently
    // offline, never block the UI, and an opt-out because it is the app's only phone-home.
    //
    // The announcement is deliberately quiet -- one balloon, and an item on the tray menu that
    // stays until the user is on the new version. Nothing is downloaded and nothing is replaced;
    // the app is portable on purpose and the link hands the decision back to the user.

    // The watch that keeps Windows' taskbar flashing in step with Settings' box and with auto-hide (see where it is
    // wired in OnStartup). Disposed on every orderly way out, just before the switch is put back. The poll is
    // slow on purpose: auto-hide changes by hand, rarely, and a few seconds' lag on it costs nothing.
    IDisposable? quietTaskbarWatch;
    static readonly TimeSpan QuietTaskbarPoll = TimeSpan.FromSeconds(5);

    // How often snoozed tasks are checked for having come due (task 6da8d7eb; see where tasks are loaded).
    static readonly TimeSpan SnoozeSweep = TimeSpan.FromSeconds(30);

    // Held so the timer cannot be collected, and so the tray menu can be rebuilt with it.
    System.Windows.Threading.DispatcherTimer? updateTimer;
    ReleaseInfo? availableUpdate;

    // The Store copy's counterpart of availableUpdate: what the Microsoft Store last said it has waiting.
    // Only one of the two is ever set in a process, because PackageIdentity.IsPackaged cannot change while
    // it runs (Store packaging design: docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md).
    StoreUpdate? storeUpdate;

    // Whether Windows has been MEASURED to start Deskbar again after the Store has updated it. The Store
    // closes the running copy to replace the package, and the restart registration (CrashRestart, made at
    // startup) asks Windows to bring it back.
    //
    // Measured on 2026-10-24 by the Store package spike (scripts/store-spike.ps1, findings in
    // docs/superpowers/notes/2026-10-24-store-package-spike.md), on Windows 11 25H2, build 26200:
    // `Add-AppxPackage -ForceApplicationShutdown` of package 0.0.2 over a running 0.0.1 closed it, and
    // Windows started Deskbar again by itself 38 s after the install began, from the 0.0.2 folder, with
    // sihost as the parent and not elevated. Nothing in the script started it.
    //
    // What true changes: the Store offer (UpdateChannel.OfferQuestion) is only the question, without the
    // "Deskbar will close to update; open it from Start afterwards." line. Set it back to false if a later
    // Windows stops bringing the app back, and the line returns.
    const bool RestartProven = true;

    void StartUpdateChecks()
    {
        // The only gate. With it off nothing below ever runs, so no request leaves the machine.
        if (manager?.State.CheckForUpdates != true)
        {
            ClickTrace.Write("update checks off (State.CheckForUpdates is not true)");
            return;
        }

        // The first check is on a delay rather than immediate. Startup is already the busiest moment
        // this process has -- desktop enumeration, the placement sweep, the rename sweep -- and an
        // update is never so urgent that it cannot wait half a minute for them.
        updateTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        updateTimer.Tick += (_, _) =>
        {
            // Every FIVE MINUTES after the first tick. Petre: "check new version every 5 minutes, not
            // every 24 hours."
            //
            // Daily was chosen when the check was the app's only phone-home and the announcement was a
            // balloon nobody ever saw. Neither is true now: the announcement is a dialog, and it fires
            // ONCE PER RELEASE (see the availableUpdate guard in CheckForUpdate), so a short interval
            // makes the news arrive sooner without making the app any noisier. It also makes the whole
            // path testable in a coffee break rather than overnight.
            //
            // Since every merge started releasing, "once per release" became twenty dialogs on a busy day, so
            // ordinary releases are now offered at most once a day (task 5e1e1a12, UpdateCadence). The tick stays
            // at five minutes for the two cases that still want speed: a critical release, and a copy whose owner
            // ticked "every release" in Settings.
            //
            // The cost is twelve requests an hour to GitHub's unauthenticated releases endpoint, whose
            // limit is sixty an hour PER IP. Fine for one machine, and worth knowing for a shared
            // office address: five colleagues running this would sit exactly on the limit. On such a
            // network the API answers 403 for most of the hour, so when it refuses, the check asks
            // github.com's own release pages instead, which do not count against that limit
            // (UpdateService.NewerThanRunningAsync, WebFallback; Deskbar task 49b68e43, where "Check for
            // updates" on a corporate computer said "release check returned 403"). The Store
            // copy asks the Microsoft Store on the same beat instead (see CheckForUpdate), so none of
            // those requests go to GitHub there.
            //
            // Re-setting the interval on the running timer beats a second timer that would have to be
            // kept alive too.
            updateTimer!.Interval = TimeSpan.FromMinutes(5);
            CheckForUpdate();
            // The Pro verdict rides the same beat, so a trial that runs out or a purchase made while the
            // app runs is noticed within five minutes. Fire-and-forget: RefreshAsync never throws (see
            // Entitlement), and nothing here waits for it. barHandle is the bar's hwnd, which owns the
            // Store context; it is zero in compatibility mode, where there is no bar.
            RefreshEntitlement();
        };
        updateTimer.Start();
    }

    // Reads the Pro verdict again (Entitlement.RefreshAsync), then tells the Tiler, because Pro is the one
    // input to tiling that the manager does not hold: a trial that ends stops the grid, a purchase starts it,
    // without waiting for the next window event. RefreshAsync finishes on a thread-pool thread (the licence
    // read does not come back to the dispatcher), and the Tiler runs only on the UI thread, so the Refresh is
    // posted through the dispatcher. Fire-and-forget like the call it wraps: RefreshAsync never throws, and
    // Tiler.Refresh guards itself. `tiler` is read when the refresh lands, so a refresh racing startup or exit
    // finds it null and does nothing.
    //
    // The Pro reminder line is repainted on the same landing: a purchase takes it away, and since this runs on the
    // five-minute tick, a new day brings it back without a restart (FloatingBar.ProReminder.cs). So is Settings'
    // Deskbar Pro tab when Settings is open (ManageWindow.Pro.cs), so it turns into the thank-you as soon as Pro is bought.
    void RefreshEntitlement() => _ = RefreshEntitlementAsync();

    // The same, as a task that completes once the repaint has run on the UI thread: Settings' "Check again" awaits it
    // so its "Checked at" note is written after the new answer is on screen, not before.
    Task RefreshEntitlementAsync() =>
        Entitlement.RefreshAsync(barHandle)
            .ContinueWith(_ => Dispatcher.InvokeAsync(() =>
            {
                tiler?.Refresh();
                // Pro can decide whether anything is tiled at all. Null until the bar is up, which binds them itself.
                RebindTileJumpsIfChanged();
                floatingBar?.PaintProReminder();
                manageWindow?.PaintPro();
            }).Task, TaskScheduler.Default)
            .Unwrap();

    // Whether the Pro reminder line is due right now: ProReminder.Due (Core.Licensing) over the live verdict, the two
    // dates in AppState, the active time used since the start date (the time tracker, the same numbers as Settings'
    // Time tab) and today's LOCAL date, since "once a day" means the user's day. No tracker (compatibility mode,
    // which has no bar anyway) counts as no use, so the line never shows there.
    //
    // A developer can see the line at once instead of waiting: DESKBAR_PRO_REMINDER=now, honoured ONLY together with
    // DESKBAR_APPDATA (a scratch root), the same pairing as ProEntitlement's DESKBAR_PRO, so it can never turn on in
    // an everyday copy. It skips only the quiet weeks and hours; Pro and "Not now" still hide the line.
    bool ProReminderDue(WorkspaceManager manager)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var showNow = AppPaths.RootOverridden && Environment.GetEnvironmentVariable("DESKBAR_PRO_REMINDER") == "now";
        var since = showNow ? today.AddDays(-Core.Licensing.ProReminder.QuietDays) : manager.State.ProReminderSince;
        var used = showNow ? Core.Licensing.ProReminder.QuietHours
            : since is { } start && timeTracker is { } tracker ? tracker.Time.TotalSince(start) : TimeSpan.Zero;
        return Core.Licensing.ProReminder.Due(Entitlement.Current.IsPro, since, manager.State.ProReminderDismissedOn, today, used);
    }

    // "Get Pro" on the reminder line. The Store copy buys the add-on through the Store's own purchase dialog
    // (StorePurchase), then reads the verdict again at once so the line goes away without waiting for the
    // five-minute tick. The GitHub copy has no Store licence to hold an add-on, so Deskbar Pro is bought inside the
    // Store copy (the settings carry over: both copies share %APPDATA%\Deskbar). It says so first and then opens
    // the Store (OpenStoreForPro). Petre, 2026-11-22, after Get Pro took him to the bare web listing: that page
    // does not mention Pro at all, so a GitHub user could not tell what to do there.
    // A purchase that fails says why and offers the Store page instead; a cancelled dialog says nothing.
    async void GetPro()
    {
        // Store-build behaviour, docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md.
        if (!PackageIdentity.IsPackaged)
        {
            if (MessageBox.Show(
                    "Deskbar Pro is bought in the Microsoft Store copy of Deskbar.\n\n" +
                    "Install Deskbar from the Store: your workspaces and settings come along. Then choose Get Pro there to buy it.",
                    "Deskbar Pro", MessageBoxButton.OKCancel, MessageBoxImage.Information) == MessageBoxResult.OK)
                OpenStoreForPro();
            return;
        }

        var bought = await Deskbar.Windows.Store.StorePurchase.BuyProAsync(barHandle);
        ClickTrace.Write($"pro: purchase {(bought.IsSuccess ? (bought.Value ? "owned" : "cancelled") : "failed: " + bought.Error)}");
        if (bought.IsSuccess)
        {
            if (bought.Value) RefreshEntitlement();
            return;
        }

        if (MessageBox.Show($"Deskbar Pro could not be bought here: {bought.Error}.\n\nOpen Deskbar in the Microsoft Store instead?",
                "Deskbar", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            OpenStoreForPro();
    }

    // Deskbar's page in the Store APP (UpdateService.StoreLink, the ms-windows-store: link), which lands on
    // Install without a browser detour. A machine without the Store app (LTSC, some managed installs) has no
    // handler for that link, and the shell then throws, so the web listing is the fallback: every machine has a
    // browser (the same reason FloatingBar.Tiling's offer uses the web page).
    static void OpenStoreForPro()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(UpdateService.StoreLink) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            ClickTrace.Write($"pro: Store app link refused ({e.Message}), opening the web listing");
            OpenUrl(ProStorePage);
        }
    }

    // The Store listing on the web (Store ID 9PJX26NGFPNF), OpenStoreForPro's fallback.
    const string ProStorePage = "https://apps.microsoft.com/detail/9PJX26NGFPNF";

    // Tiling (docs/superpowers/specs/2026-11-08-tiling-design.md). Called from OnStartup on the UI thread, once,
    // and only once the manager has STARTED: the manager's own desktop-change handling subscribes in
    // manager.Start(). CurrentChanged is a FromEventPattern over Windows' own
    // CurrentChanged event, so each subscription adds its own handler to that event, and an event's multicast
    // delegate calls its handlers in the order they were added: on a desktop switch the manager settles first
    // and the Tiler then sees the result.
    //
    // Both objects are built on the UI thread on purpose (TileSurface's class header): the surface captures the
    // dispatcher for its debounce timers, and its LOCATIONCHANGE hook is installed by the Tiler from this thread
    // when something is tiled, so the callbacks arrive here. Being built here is not enough for that: the Tiler's
    // inputs include Windows' desktop change, raised on a thread of its own, so the Tiler is handed this thread's
    // scheduler (`inputs` below) and observes every input on it. App never calls Watch itself. While the desktop
    // being looked at is not tiled the Tiler narrows the hook to the empty set, so no hook is installed at all.
    //
    // Nothing else to wire: the Tiler subscribes to the manager's StateChanged and WindowMoved, the monitor's
    // events, the desktops' CurrentChanged and the surface's Settled and ScreensChanged itself, so the row menu,
    // Settings and `deskbar.cmd tile` reach it through the state they change. Pro is the only input it reads from
    // outside, through the delegate below and a Refresh after each licence refresh (RefreshEntitlement).
    void StartTiling()
    {
        if (compatibilityMode || manager is null || monitor is null || desktops is null) return;

        // "Ours" is decided the way the bar already decides it (FloatingBar.IsOwnWindow: the window's process
        // is this process), so Deskbar never tiles its own bar, Settings, a dialog of its own or the tasks panel, which is
        // docked, not a tile (TasksBoard.KeptFromTiling). The floating tasks window used to be the one exception ("maybe
        // even tile it", 2026-11-23) until it became the panel (tasks panel plan, Task 6). A task window
        // (TaskDetailWindow) does tile: it is an ordinary window, and Petre wants it "docked as regular windows are"
        // (task 4c746a42).
        tileSurface = new Windows.Tiling.TileSurface(w => TasksBoard.KeptFromTiling(w.Value));
        tiler = new Core.Tiling.Tiler(manager, desktops, monitor, tileSurface,
            // Whether this copy may tile: Pro, or anyone while tiling is free (TilingGate.Free, for now).
            () => Core.Tiling.TilingGate.Allowed(Entitlement.Current.IsPro),
            // A `tile:` line per decision when tracing is on, given the way the manager's trace is.
            trace: ClickTrace.On ? ClickTrace.Write : null,
            // A title-bar drop on a bar row wins over a tile swap (spec): while the bar is carrying one out, the
            // Tiler ignores that window's Settled and does not place it (FloatingBar.IsHeaderDropPending). Read
            // through the field, so a bar that does not exist (compatibility mode never gets here) answers no.
            dropPending: w => floatingBar?.IsHeaderDropPending(w) == true,
            // Every input observed on THIS (the UI) thread. Windows raises its desktop change on a thread of its own,
            // and a Watch made there installs the surface's hook where no message loop will ever deliver it (the
            // Tiler's class header has the measurement). Without this, tiles never heard a hand resize or a move.
            inputs: new System.Reactive.Concurrency.SynchronizationContextScheduler(
                new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)));
        // Every newcomer the Tiler places by its own rule is shown on screen (task 33cb17a9): the ring, the outlines of
        // the tiles it moved and the "opened here · Break out · Undo" label (FloatingBar.ArrivalFlash.cs). The notice is raised on
        // the UI thread during the evaluate; the bar is read when it arrives, so a bar not built yet, or none at all in
        // compatibility mode, shows nothing. Disposed with the Tiler, whose Dispose completes the stream.
        tiler.Arrivals.Subscribe(notice => floatingBar?.ShowArrival(notice));
        // A task window leaving the Inbox look drops its width cap (task 7086a39e): the Tiler forgets the maximum it
        // learned from it, so its tile can be as wide as before. Read through the field, so a later Tiler is told too.
        TaskDetailWindow.Uncapped.Subscribe(hwnd => tiler?.ForgetLimits(new Core.Domain.WindowHandle(hwnd)));
        // The tile options pill (task 44994962, FloatingBar.TileOptions.cs): rest the pointer on a tile's title bar and
        // Whole screen, the four halves and Break out drop in below it. Watched from now on; it shows only for tiles.
        floatingBar?.WatchTileTitleBars();
        // Held until the task windows left open at the last exit are back in their places (Tiler's HELD AT START, Deskbar
        // task 848f34a0): ReleaseTilingAfterRestore lets go once TasksBoard.RestoreWindows has reopened them, or, if that
        // never comes (it throws, or this start takes another path), the limit below does, so tiling cannot stay off.
        tiler.Start(held: true);
        var held = tiler;
        Observable.Timer(TilingHoldLimit)
            .ObserveOn(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher))
            .Subscribe(_ => held.Release($"the {TilingHoldLimit.TotalSeconds:0} s limit ran out"));
    }

    // The longest the Tiler is held at start (see StartTiling). The reopen itself took about seven seconds for seventeen
    // windows in the trace of 2026-12-08; this leaves room for a slow start without leaving tiling off for long.
    static readonly TimeSpan TilingHoldLimit = TimeSpan.FromSeconds(30);

    // Lets the Tiler go once the windows TasksBoard.RestoreWindows has just reopened have been put on their workspaces
    // (Tiler's HELD AT START). Each one is put back by BringTaskWindowHere, which asks the shell again up to
    // TaskWindowPlaceTries times, TaskWindowPlaceRetry apart, until it has placed the window; so two retries past the
    // last of those, every reopened window sits where it was left, on its own desktop, and the first fill sees them all.
    // With no window to reopen there is nothing to wait for.
    void ReleaseTilingAfterRestore(int reopened)
    {
        if (tiler is not { } held) return;
        if (reopened == 0)
        {
            held.Release();
            return;
        }
        Observable.Timer(TimeSpan.FromTicks(TaskWindowPlaceRetry.Ticks * (TaskWindowPlaceTries + 2)))
            .ObserveOn(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher))
            .Subscribe(_ => held.Release());
    }

    // Fire-and-forget on purpose: nothing waits for the answer and nothing reports its absence.
    // `async void` is the honest signature for that -- there is no caller to hand a Task to -- and
    // it is safe here because the awaited method catches every failure it can produce and returns
    // it as a Result rather than throwing.
    async void CheckForUpdate()
    {
        // The Store copy asks the Store and never GitHub (Store packaging design:
        // docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md): only the Store can update
        // a package, so a GitHub release is no use to it, and DownloadAndRestart must never run there.
        if (PackageIdentity.IsPackaged)
        {
            CheckTheStore();
            return;
        }

        var latest = await UpdateService.NewerThanRunningAsync().ConfigureAwait(true);

        // TRACED, every outcome, and this line is why: the whole path is silent on purpose, so
        // "i didn't get a notification" is indistinguishable from four different things -- the check
        // never ran, the request failed, there is no newer release, or the balloon was raised and
        // Windows did not draw it. Petre hit exactly that ambiguity testing #71 against a build
        // stamped one version behind, and there was nothing to read.
        ClickTrace.Write(
            latest.IsFailure ? $"update check failed: {latest.Error}"
            : latest.Value.HasNoValue ? $"update check: {UpdateService.RunningVersion} is current"
            : $"update check: {latest.Value.Value.Version} available, running {UpdateService.RunningVersion}");

        // Nothing newer, so this copy is current: start the daily clock here if it has never run (task 5e1e1a12,
        // UpdateCadence), so the day counts from now rather than from the first release that comes out after it.
        if (latest.IsSuccess && latest.Value.HasNoValue && manager is { State.LastUpdateOffer: null } current)
            current.StampUpdateOffer(DateTimeOffset.Now, null);

        // A failure is today's answer, not a problem: no network, a proxy, or GitHub's API rate-limiting
        // a shared IP while github.com itself is also unreachable (a rate-limited API alone is covered by
        // the github.com fallback inside NewerThanRunningAsync). The next tick asks again, and the user is
        // never told any of it.
        if (latest.IsFailure || latest.Value.HasNoValue) return;

        var release = latest.Value.Value;

        // NOT YET DOWNLOADABLE, so not yet news. Petre, seconds after a release was published: "when
        // checking for new version, if there's no exe attached to the release, don't say there's a new
        // version and suggest that the user goes and downloads it manually, wait for the exe."
        //
        // Publishing a release is what STARTS the build that attaches its executable, so for the two or
        // three minutes that takes, the release exists with nothing on it. A check every five minutes
        // lands in that window routinely -- it did on the very first release after the interval changed.
        // Saying nothing and asking again on the next tick is the whole fix: by then the exe is there.
        if (!UpdateCheck.CanDownload(release))
        {
            ClickTrace.Write($"update {release.Version} has no executable yet, waiting for the next check");
            return;
        }

        // A download is under way (the offer's, or one installing by itself): decide nothing now. Stamping the day's offer
        // or taking this release as announced here would strand it if that download then failed, since every later tick
        // would call it already announced. The next tick asks again, once the download has ended one way or the other.
        if (updating)
        {
            ClickTrace.Write($"update {release.Version} found while a download is under way, asking again next tick");
            return;
        }

        // Already announced this exact version. The daily tick would otherwise re-balloon the same
        // release every day for as long as the user chooses not to update, which is nagging.
        //
        // Unless THIS answer knows the release is critical and the earlier one did not. The github.com
        // fallback (UpdateService.NewerThanRunningAsync, used while the API is rate-limited, Deskbar task
        // 49b68e43) never reads the release notes, so its answer carries no CriticalSince. On an office
        // network the first tick to see a release is usually a fallback one, which moves the menu item to
        // it quietly; without this condition the API's later answer, the one that says "critical", would
        // stop here and the critical offer would never be made. UpdateCadence still offers a critical
        // release only once (CriticalNotYetOffered), so letting it through here cannot nag.
        if (availableUpdate?.Version == release.Version
            && (release.CriticalSince is null || availableUpdate.CriticalSince == release.CriticalSince))
        {
            ClickTrace.Write($"update {release.Version} already announced, staying quiet");
            return;
        }

        // HOW OFTEN (task 5e1e1a12, UpdateCadence has the rule): at most one ordinary offer a day, unless this copy
        // asked for every release (Settings' box, Petre's copy) or the release fixes something critical that no offer
        // has covered yet. A release held back gets no dialog and no balloon, and the next tick asks again; by the
        // time the day is up it is usually a newer release that gets offered.
        if (manager is { } state)
        {
            var now = DateTimeOffset.Now;
            var verdict = UpdateCadence.Decide(UpdateService.RunningVersion, release, state.State.UpdateEveryRelease,
                state.State.LastUpdateOffer, state.State.LastUpdateOfferVersion, now);
            ClickTrace.Write($"update {release.Version}: {verdict}" +
                $" (critical since {release.CriticalSince ?? "none"}, every release {state.State.UpdateEveryRelease}," +
                $" last offer {state.State.LastUpdateOfferVersion ?? "none"} at {state.State.LastUpdateOffer?.ToString("u") ?? "never"})");
            if (verdict != UpdateCadence.Verdict.Offer)
            {
                if (verdict == UpdateCadence.Verdict.StartClock) state.StampUpdateOffer(now, null);
                // An earlier offer already said no and left its "Update to ..." item on the menus. Move that item up to
                // this newer release quietly, with no dialog and no balloon, so taking it later installs the newest
                // build rather than the one offered this morning. With no earlier offer there is no item to move.
                // A copy that installs by itself and already has a download waiting keeps waiting for it, and does not
                // fetch this newer one too: 75 MB per release for someone never away long enough would pile up exes, and
                // the old-version cleanup at the next start would keep a never-run one as the way back. The restarted
                // copy finds the newer release on its own checks.
                if (readyRelease is not null)
                {
                    ClickTrace.Write($"update {release.Version}: {readyRelease.Version} is downloaded and waiting, leaving it at that");
                    return;
                }
                if (availableUpdate is not null)
                {
                    availableUpdate = release;
                    pendingUpdate = ($"Update to {release.Version}…", () => OfferUpdate(release));
                    RefreshTrayMenu();
                }
                return;
            }
            state.StampUpdateOffer(now, release.Version);
        }
        availableUpdate = release;

        // Installed by itself instead of offered, when the owner ticked the box (AppState.AutoUpdate, AutoInstall): the
        // same release, chosen by the same cadence, downloaded quietly and restarted into once the user is away. Its
        // failures fall back to the offer below, so the box can only ever make an update quieter, never lose one.
        if (AutoInstallApplies)
        {
            InstallWhenAway(release);
            return;
        }

        Announce(release.Version, $"Update to {release.Version}…", () => OfferUpdate(release));

        // ...and then ASK, with a real dialog, rather than trusting the balloon (#123).
        //
        // The original design was deliberately quiet: one balloon, plus a tray menu item, and no
        // interruption. That assumed the balloon appears. Measured on Petre's machine it never does:
        // there is no per-app notification key, the process has no AppUserModelID and the app is a
        // portable exe with no Start-menu shortcut, so Windows has no identity to attribute a toast to
        // and drops it. Petre, after a full end-to-end test: "i didn't see the update", then "popup".
        //
        // So the quiet channel is the one that was never seen, and the announcement now costs an
        // interruption ONCE PER RELEASE -- the availableUpdate guard above is what keeps it to once,
        // including across the daily tick. Answering No leaves the tray menu item exactly as it was, so
        // the decision remains reversible without the app asking twice.
        OfferUpdate(release);
    }

    // The menu item and the balloon, which the manual check (#110) shares: it has to leave the tray
    // in the same state a background check would, or asking by hand and then dismissing the dialog
    // would lose the news the check just found.
    //
    // ConfigureAwait(true) on both callers' awaits put us back on the dispatcher, which these need.
    //
    // Takes the version, the menu label and what the item opens rather than a ReleaseInfo, so the Store
    // copy's checks (CheckTheStore, CheckForUpdateNow) announce through the same two channels with their
    // own label and their own offer.
    void Announce(string version, string label, Action open)
    {
        pendingUpdate = (label, open);
        RefreshTrayMenu();

        // The balloon is BEST EFFORT and always has been, which the trace now says out loud. It is a
        // Shell_NotifyIcon balloon, so whether anything appears is Windows' decision: notifications
        // off, Focus Assist, a full action centre, or simply a shell that drops it. The tray MENU item
        // set above is the channel that does not depend on any of that, and it stays until the user is
        // on the new version -- so a missing balloon is a missed glance, not a missed update.
        try
        {
            trayIcon!.ShowNotification(
                title: $"Deskbar {version} is available",
                message: $"You are running {UpdateService.DisplayVersion}. Click here to update.");
            ClickTrace.Write($"update {version} announced: menu item set, balloon requested");
        }
        catch (Exception e)
        {
            // Never worth losing the app over, and never worth losing the menu item over either: it is
            // already set by the time we get here.
            ClickTrace.Write($"update {version} announced: menu item set, balloon threw {e.GetType().Name}: {e.Message}");
        }
    }

    // #110: "check for new version as a right-click menu option."
    //
    // The same check the timer runs, with the opposite manners at every step. The background check
    // is silent about everything -- no network, a proxy, GitHub rate-limiting a shared IP are all
    // just today's answer -- because nobody asked it anything. This one was asked, and somebody is
    // waiting on the reply, so all three outcomes get a dialog: a newer version, no newer version,
    // or a check that could not be made.
    //
    // "No newer version" is the important one and the reason the item was left out until now: a
    // button that usually reports nothing looks broken every time it works correctly. Saying which
    // version is running turns that into an answer.
    //
    // NOT gated on State.CheckForUpdates, deliberately. That setting exists because the automatic
    // check is the app's only phone-home, so what it governs is the UNPROMPTED request. Clicking
    // this IS the prompt, and refusing to answer a direct question because of an opt-out from being
    // asked without prompting would be the wrong reading of it.
    async void CheckForUpdateNow()
    {
        // A test build is never updated, so asking GitHub would only mislead: its patch number is the git height
        // (2.6.208) while releases count up one at a time (2.6.58), so the check calls the test build current. That
        // answer is what left Petre on one for a night (Deskbar task 7dd83c89). Asked by hand, it says what it is
        // and offers the restart into the installed release, or the releases page when none is installed.
        if (IsTestBuild)
        {
            AnswerAsTestBuild();
            return;
        }

        // The tooltip is the only progress there is room for, and the same one DownloadAndRestart
        // uses. A menu item that closes and then says nothing for two seconds looks like a click
        // that missed.
        var wasTip = trayIcon!.ToolTipText;
        trayIcon.ToolTipText = "Deskbar — checking for updates…";

        // The Store copy asks the Store and never GitHub (Store packaging design:
        // docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md), with the same manners as
        // below: every outcome gets an answer, because somebody asked.
        if (PackageIdentity.IsPackaged)
        {
            var fromStore = await StoreUpdates.NewerAsync(barHandle).ConfigureAwait(true);
            trayIcon.ToolTipText = wasTip;
            AnswerFromStore(fromStore);
            return;
        }

        var latest = await UpdateService.NewerThanRunningAsync().ConfigureAwait(true);

        trayIcon.ToolTipText = wasTip;

        if (latest.IsFailure)
        {
            if (MessageBox.Show(
                    $"Could not check for updates:\n{latest.Error}\n\nOpen the releases page instead?",
                    "Deskbar", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                OpenUrl(UpdateService.ReleasesPage);
            return;
        }

        if (latest.Value.HasNoValue)
        {
            MessageBox.Show(
                $"You are running {UpdateService.DisplayVersion}, which is the latest version.",
                "Deskbar", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var release = latest.Value.Value;

        // Asked by hand, so this one ANSWERS rather than staying silent -- but it still does not send
        // anybody to a release page with nothing on it. The wait is short and knowing that is the useful
        // part (#144).
        if (!UpdateCheck.CanDownload(release))
        {
            MessageBox.Show(
                $"Deskbar {release.Version} has just been published, but its download is still being built.\n\n" +
                "It is usually ready a few minutes later, and Deskbar will offer it on its own.",
                "Deskbar", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Already on its way through the quiet install (AppState.AutoUpdate): say so rather than download it a second
        // time. Downloaded and waiting for the user to be away, it is offered as the restart it is; still downloading, the
        // user is told that, since an offer now would be refused by ClearForOffer and show nothing at all.
        if (readyRelease?.Version == release.Version)
        {
            if (!ClearForOffer(release.Version)) return;
            Ask($"Deskbar {release.Version} is downloaded. Restart into it now?", "Restart", RestartIntoReady);
            return;
        }
        if (updating)
        {
            MessageBox.Show(
                $"Deskbar {release.Version} is available, and an update is downloading now.",
                "Deskbar", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Announced as well as offered, so declining the dialog leaves the news on the tray menu
        // rather than throwing it away. The version guard the background check uses is deliberately
        // not here: asking by hand should always answer, even for a release already announced.
        availableUpdate = release;
        Announce(release.Version, $"Update to {release.Version}…", () => OfferUpdate(release));
        OfferUpdate(release);
    }

    // --- installing updates by themselves (AppState.AutoUpdate) ------------------------------
    //
    // Opt-in, off by default: the rules (which copies, how long "away" is) are Deskbar.Core.Updates.AutoInstall's.
    // CheckForUpdate hands a due release here instead of offering it; this downloads it with no window, puts "Restart to
    // update" on the tray menu for anyone who wants it now, and otherwise restarts into it through the same HandOver the
    // offer's button uses once nobody has touched the keyboard or mouse for AutoInstall.AwayFor.

    // Read fresh every time rather than cached: the box in Settings can be ticked or unticked while the app runs.
    bool AutoInstallApplies =>
        AutoInstall.Applies(manager?.State.AutoUpdate == true, PackageIdentity.IsPackaged, IsTestBuild);

    // The release downloaded and waiting for the user to be away, and where its exe is. Both null when nothing waits.
    ReleaseInfo? readyRelease;
    string? readyExe;

    // Watches for the user being away while an update waits; started by the first quiet download, stopped by the restart.
    System.Windows.Threading.DispatcherTimer? awayTimer;

    // `async void` for the reason CheckForUpdate gives: fire-and-forget from the check, and DownloadAsync returns its
    // failures as a Result rather than throwing.
    async void InstallWhenAway(ReleaseInfo release)
    {
        // One download at a time, quiet or asked for: both write the same file beside the exe. CheckForUpdate already
        // asks nothing while one runs (it would strand the release otherwise), so this is the belt to that brace.
        if (updating)
        {
            ClickTrace.Write($"update {release.Version}: another download is under way, not installing it now");
            return;
        }

        updating = true;
        ClickTrace.Write($"update {release.Version}: installing by itself, downloading quietly");
        var downloaded = await UpdateService.DownloadAsync(release).ConfigureAwait(true);
        updating = false;

        if (downloaded.IsFailure)
        {
            // Told the ordinary way instead, exactly as a copy without the box would have been: the menu item and the
            // offer, whose Update retries the download with a progress window and explains a second failure.
            ClickTrace.Write($"update {release.Version}: the quiet download failed ({downloaded.Error}), offering it instead");
            Announce(release.Version, $"Update to {release.Version}…", () => OfferUpdate(release));
            OfferUpdate(release);
            return;
        }

        readyRelease = release;
        readyExe = downloaded.Value;
        ClickTrace.Write($"update {release.Version}: downloaded to {readyExe}, restarting into it once the user is away");

        // No balloon and no dialog: this path is the quiet one. The tray item is there for someone who looks.
        pendingUpdate = ($"Restart to update to {release.Version}", RestartIntoReady);
        RefreshTrayMenu();

        // Every 30 s: a restart a little late after three idle minutes is fine, and the check is one GetLastInputInfo.
        if (awayTimer is null)
        {
            awayTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            awayTimer.Tick += (_, _) => RestartIfAway();
        }
        awayTimer.Start();
    }

    void RestartIfAway()
    {
        // Nothing waits, or a download (an offer's) is writing beside the exe right now.
        if (readyRelease is null || updating) return;
        var holds = RestartHolds();
        if (!AutoInstall.MayRestart(manager?.State.AutoUpdate == true, manager?.State.CheckForUpdates == true,
                new InputActivity().SinceLastInput(), holds.Count > 0))
        {
            // Traced only when the user IS away and something holds the restart, so the log says why an idle machine
            // did not update without a line every 30 s while someone works.
            if (holds.Count > 0 && new InputActivity().SinceLastInput() >= AutoInstall.AwayFor)
                ClickTrace.Write($"update {readyRelease.Version}: away, but held by {string.Join(", ", holds)}");
            return;
        }
        ClickTrace.Write($"update {readyRelease.Version}: the user is away, restarting into it");
        RestartIntoReady();
    }

    // What a restart now would cut off or throw away, named for the trace; empty when nothing holds it (review of this
    // change: three idle minutes alone are not enough). Each lives only in this process's memory:
    //   - a modal dialog: a DispatcherTimer still ticks inside its nested loop, and the restart would tear the app down
    //     under a question nobody has answered;
    //   - the new-task window or its draft (TasksBoard.HoldsUnsavedWork);
    //   - starts waiting under the usage pace (ClaudeSessions.HoldsStarts), which a close ends quietly;
    //   - a start on its way to a paired server (HostedStarts.StartsUnderWay);
    //   - a full-screen or presentation app, or "busy" (SHQueryUserNotificationState): someone watching a video, giving a
    //     talk or sharing the screen does not touch the keyboard, and the bar's strips undocking and docking again would
    //     move their work area twice in front of them.
    IReadOnlyList<string> RestartHolds() =>
        new (bool Holds, string Name)[]
        {
            (System.Windows.Interop.ComponentDispatcher.IsThreadModal, "a modal dialog"),
            (tasksBoard?.HoldsUnsavedWork == true, "a new task being written"),
            (claudeSessions?.HoldsStarts == true, "starts waiting to run"),
            (hostedStarts?.StartsUnderWay == true, "a start on its way to a server"),
            // A session that asked to move here once its turn ends (`task restart --after-turn`, Deskbar task baf4e710):
            // the queue lives in memory, so a restart now would drop the move with the session already idle on the server.
            // One being started here for the paired PC (Deskbar task 7fa337d4): a session moved here cold may be compacted for
            // minutes first, and a restart then would leave that `claude` writing the transcript the next start resumes.
            (remoteHosting?.StartsUnderWay == true, "a session starting for the paired PC"),
            (sessionMover?.HasQueuedMoves == true, "a session waiting to move"),
            // A move under way (Deskbar task 06a12c6c: the automatic ones come by themselves): a restart would cut it short.
            (sessionMover?.MovesUnderWay == true, "a session moving to another machine"),
            (UserIsPresenting(), "a full-screen or presentation app"),
        }.Where(hold => hold.Holds).Select(hold => hold.Name).ToList();

    // QUNS_BUSY (2), QUNS_RUNNING_D3D_FULL_SCREEN (3) and QUNS_PRESENTATION_MODE (4): the states in which Windows itself
    // holds back notifications because someone is watching or presenting. Any failure to ask reads as not presenting.
    static bool UserIsPresenting() =>
        SHQueryUserNotificationState(out var state) == 0 && state is 2 or 3 or 4;

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    static extern int SHQueryUserNotificationState(out int state);

    // The tray item's action and the away timer's. A dialog the user left open (an offer for this or an older version)
    // is closed first: it would otherwise be the last thing of this copy on screen.
    void RestartIntoReady()
    {
        // Not while a download is writing beside the exe (the offer's): HandOver's failure path would clear `updating`
        // under it. The tray item stays, so it can be taken once that download has ended.
        if (updating || readyRelease is not { } release || readyExe is not { } exe) return;
        awayTimer?.Stop();
        readyRelease = null;
        readyExe = null;
        if (openOffer is { IsLoaded: true } offer) offer.Close();

        // Could not start it (the file was removed, or blocked): this copy carries on, and the update goes back to being
        // offered the ordinary way rather than retried quietly every 30 s.
        if (!HandOver(exe, release.Version, progress: null))
        {
            Announce(release.Version, $"Update to {release.Version}…", () => OfferUpdate(release));
        }
    }

    // --- the Store copy's update path ------------------------------------------------------
    //
    // Store packaging design: docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md.
    // Reached only when PackageIdentity.IsPackaged (the forks at the top of CheckForUpdate and
    // CheckForUpdateNow). The shape is the GitHub path's: a silent background check that announces once
    // per version, a manual check that always answers, one offer on screen. What differs is the source
    // (StoreUpdates rather than UpdateService) and the install: the Store replaces the package itself and
    // closes Deskbar to do it, so there is no download window and no handover of our own.

    // The timer's check. Silent and traced, exactly like the GitHub check it stands in for: a failure is
    // today's answer and the next tick asks again.
    async void CheckTheStore()
    {
        var newer = await StoreUpdates.NewerAsync(barHandle).ConfigureAwait(true);

        ClickTrace.Write(
            newer.IsFailure ? $"update check (the Store) failed: {newer.Error}"
            : newer.Value.HasNoValue ? $"update check (the Store): {UpdateService.RunningVersion} is current"
            : $"update check (the Store): {newer.Value.Value.Version} available{(newer.Value.Value.Mandatory ? " (mandatory)" : "")}, running {UpdateService.RunningVersion}");

        if (newer.IsFailure || newer.Value.HasNoValue) return;

        var update = newer.Value.Value;

        // Once per version, for the same reason as the GitHub check: five-minute ticks would otherwise
        // re-ask about the same update for as long as the user chooses to wait.
        if (storeUpdate?.Version == update.Version)
        {
            ClickTrace.Write($"update {update.Version} (the Store) already announced, staying quiet");
            return;
        }

        storeUpdate = update;
        Announce(update.Version, "Update from the Store…", () => OfferFromStore(update));
        OfferFromStore(update);
    }

    // The manual check's answer from the Store, with the GitHub path's manners: every outcome gets a
    // dialog. There is no "open the releases page instead" on a failure: GitHub's releases are the
    // direct build, and the Store copy cannot install one.
    void AnswerFromStore(Result<Maybe<StoreUpdate>> fromStore)
    {
        if (fromStore.IsFailure)
        {
            MessageBox.Show(
                $"Could not check the Store for updates:\n{fromStore.Error}",
                "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (fromStore.Value.HasNoValue)
        {
            MessageBox.Show(
                $"You are running {UpdateService.DisplayVersion}, which is the latest version in the Store.",
                "Deskbar", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Announced as well as offered, as in the GitHub path, so declining leaves the item on the tray
        // menu; and no once-per-version guard, because asking by hand should always answer.
        var update = fromStore.Value.Value;
        storeUpdate = update;
        Announce(update.Version, "Update from the Store…", () => OfferFromStore(update));
        OfferFromStore(update);
    }

    // The one question, worded by UpdateChannel for the Store. No second button: the GitHub offer's
    // "Microsoft Store" link is for the direct build, and this copy already is the Store's.
    void OfferFromStore(StoreUpdate update)
    {
        if (!ClearForOffer(update.Version)) return;
        Ask(UpdateChannel.OfferQuestion(true, update.Version, RestartProven), UpdateChannel.OfferButton(true), () => InstallFromStore());
    }

    // Hands the install to the Store. `async void` for the same reason as DownloadAndRestart: this is the
    // end of a click, with no caller to hand a Task to.
    //
    // NOT registered for restart here, although the design asks for a registration before the install:
    // CrashRestart.Register already ran at startup, in every copy that got past the single-instance guard,
    // and a registration lasts for the life of the process, so a second call would only repeat it. Its
    // flags leave the patch restart on (only RESTART_NO_REBOOT is set), which is the restart an installer
    // that closes the app through Restart Manager asks for. The spike watched the Store-style update bring
    // Deskbar back by itself (RestartProven).
    async void InstallFromStore()
    {
        // No new offer while the Store is installing: the answer to this one is still arriving.
        updating = true;
        ClickTrace.Write($"update from the Store requested{(storeUpdate is { } update ? $" ({update.Version})" : "")}");

        var outcome = await StoreUpdates.InstallAsync(barHandle).ConfigureAwait(true);

        // Reached only when the Store did NOT end this process, which it does when it replaces the package.
        // StoreUpdates.OutcomeOf has already turned the Store's state into one of four cases:
        //   Cancelled: the user said no in the Store's own UI, which they just saw, so nothing more is shown.
        //   Deferred: the Store downloaded it but could not replace a running package; it lands at the next
        //     start, and the user, who asked, is told so rather than left wondering why nothing changed.
        //   Installed: never produced today (see StoreInstallOutcome); traced only, since the Store's restart
        //     is what the user would see.
        //   Failed: the old warning, with the Store's reason.
        updating = false;
        switch (outcome)
        {
            case StoreInstallOutcome.Cancelled:
                ClickTrace.Write("update from the Store: cancelled in the Store's own window");
                break;
            case StoreInstallOutcome.Installed:
                ClickTrace.Write("update from the Store: installed, waiting for the Store to restart Deskbar");
                break;
            case StoreInstallOutcome.Deferred:
                ClickTrace.Write("update from the Store: downloaded, applied at the next start");
                MessageBox.Show(
                    "The update is downloaded and will be applied the next time Deskbar starts.",
                    "Deskbar", MessageBoxButton.OK, MessageBoxImage.Information);
                break;
            case StoreInstallOutcome.Failed failed:
                ClickTrace.Write($"update from the Store failed: {failed.Message}");
                MessageBox.Show(
                    $"Could not update from the Store:\n{failed.Message}",
                    "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning);
                break;
        }
    }

    // Petre: "i clicked it, it disappeared."
    //
    // He clicked the balloon and nothing happened, because nothing was listening: only the tray
    // MENU item did anything, and a notification that says "click here" and then does not is worse
    // than one that says nothing. Wired once, at startup, rather than per notification -- WPF
    // routed-event handlers accumulate, and re-adding one on every check would fire the flow twice
    // after the second check, three times after the third.
    //
    // `availableUpdate` rather than a captured release: the click arrives long after the check, and
    // the field is the one that is still current. The Store copy's field is storeUpdate; only one of the
    // two is ever set, because a process is packaged or not for its whole life (Store packaging design:
    // docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md).
    void OnUpdateNotificationClicked()
    {
        if (availableUpdate is { } release) OfferUpdate(release);
        else if (storeUpdate is { } update) OfferFromStore(update);
    }

    // Petre: "it should just tell me -- new version available, do you want to update? if i do, then
    // it should download the new one and restart to the new one."
    //
    // ONE question, not three. An earlier shape asked to download, then asked again whether to
    // restart; that is two dialogs for a decision the user already made by saying yes.
    // The one update question on screen, so a newer version can take an older one's place (see UpdateOffer).
    UpdateOffer? openOffer;

    // A download (or the Store's install) is under way: no new question while the answer to the last one
    // is still arriving.
    bool updating;

    // The two rules every offer obeys before it asks, shared by the GitHub offer below and the Store's
    // (OfferFromStore). False means do not ask now.
    bool ClearForOffer(string version)
    {
        if (updating)
        {
            ClickTrace.Write($"update {version} found while another downloads, not asked");
            return false;
        }

        // Only the newest version is asked about. Petre: "when there are multiple new versions, app shows many
        // popups with all the versions; let's close all previous versions when showing a new version".
        if (openOffer is { IsLoaded: true } older)
        {
            ClickTrace.Write($"update offer replaced by {version}");
            older.Close();
        }

        return true;
    }

    void OfferUpdate(ReleaseInfo release)
    {
        if (!ClearForOffer(release.Version)) return;

        // A release with no exe attached can still be looked at, which is what the link is for.
        // Reached when a build was published without its artifact, or when the asset failed the
        // github.com/https checks in UpdateCheck.
        if (release.AssetName is null)
        {
            Ask($"Deskbar {release.Version} is available, but this release has no downloadable executable.",
                "Open release page", () => OpenReleasePage(release));
            return;
        }

        // DisplayVersion, not RunningVersion. Petre, reading the dialog: "that sha next to the version is
        // strange, get rid of it in the notification." A build from source carries a "+f3fe1779b7e0f..."
        // suffix in its InformationalVersion, which is the right thing to COMPARE and the wrong thing to
        // read. UpdateCheck.ForDisplay trims it. The traces keep the full string deliberately -- there,
        // knowing exactly which build asked is the entire point.
        // ONE LINE. Petre, on what this used to say: "version you're running is kept not replaced. why
        // does that matter? scrap that message", and then, of what was left, "too much information".
        //
        // Everything cut was true and none of it was the user's decision. That the old exe survives, that
        // the download lands beside it, which version is running: facts about how the update is
        // implemented, offered to somebody who is being asked one question. The progress window says what
        // happens next, which is the job it was added for, so this dialog only has to ask.
        //
        // The one addition is the Microsoft Store, and only while there is a listing to send anyone to
        // (UpdateService.StoreProductId, filled in since the listing went live; empty, this dialog is
        // exactly as it was).
        // It is a second button beside Update that opens the listing; "Not now", Esc and the window's X
        // still only close the offer.
        //
        // The words come from UpdateChannel, which keeps the direct build's question and button exactly
        // as they were and holds the Store copy's beside them (OfferFromStore).
        var onStore = UpdateService.StoreProductId.Length > 0;
        Ask(UpdateChannel.OfferQuestion(false, release.Version, RestartProven) + (onStore ? "\n\nAlso on the Microsoft Store." : ""),
            UpdateChannel.OfferButton(false), () => DownloadAndRestart(release),
            onStore ? "Microsoft Store" : null, onStore ? () => OpenUrl(UpdateService.StoreLink) : null);
    }

    // `alternative`/`onAlternative`: an optional second action button between the primary one and "Not now"
    // (the Store link above); both null, the offer has only the primary button and "Not now".
    void Ask(string question, string accept, Action onAccept, string? alternative = null, Action? onAlternative = null)
    {
        openOffer = new UpdateOffer(question, accept, onAccept, alternative, onAlternative);
        openOffer.Closed += (sender, _) => { if (ReferenceEquals(openOffer, sender)) openOffer = null; };
        openOffer.Show();
        openOffer.Activate();
    }

    // Downloads, then starts the new exe and stands down.
    //
    // `async void` for the same reason as the check: this is the end of an event, and there is no
    // caller to hand a Task to.
    async void DownloadAndRestart(ReleaseInfo release)
    {
        // A WINDOW, not the tray tooltip this used to set. Petre: "add a notification to downloading,
        // then restarting, so the user knows what's happening." A tooltip exists only while the pointer
        // rests on the tray icon, which nobody does while waiting for something they just asked for, so
        // the old version was silent in practice for the entire download.
        //
        // Not a balloon either, and that is settled rather than preference: this app cannot deliver one
        // (#123). No AppUserModelID and no Start-menu shortcut, so Windows has nothing to attribute a
        // toast to and drops it. The announcement became a dialog for that reason; progress follows it.
        var progress = new UpdateProgress(release.Version);
        progress.Show();
        updating = true;

        // Marshalled, because the copy loop reports from whichever thread the stream continuation lands
        // on, and these are WPF controls.
        var downloaded = await UpdateService.DownloadAsync(
                release,
                (bytes, total) => progress.Dispatcher.BeginInvoke(() => progress.Downloaded(bytes, total)))
            .ConfigureAwait(true);

        if (downloaded.IsFailure)
        {
            updating = false;
            progress.Close();
            // Told, not swallowed: unlike the background check, the user asked for this and is
            // waiting on it. The page is the way through -- the commonest cause is a folder this
            // process cannot write to, and downloading by hand works fine.
            if (MessageBox.Show(
                    $"Could not download {release.Version}:\n{downloaded.Error}\n\nOpen the release page instead?",
                    "Deskbar", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                OpenReleasePage(release);
            return;
        }

        HandOver(downloaded.Value, release.Version, progress);
    }

    // Starts the downloaded exe and stands down: the end of the offer's "Update" (DownloadAndRestart, with its progress
    // window) and of an update installing by itself once the user is away (RestartIfAway, with no window: nobody is
    // looking, and a quiet install must not pop up anything). False when the new exe could not be started and this copy
    // carries on; true once it is standing down.
    bool HandOver(string exe, string version, UpdateProgress? progress)
    {
        // RELEASED BEFORE the new process starts, and this is the part that makes the handover work
        // at all. Both instances exist for a moment, and the single-instance guard is the first
        // thing the new one runs -- so a mutex still held here means the new version says
        // "Deskbar is already running" and quits, leaving the user on the old one with no clue
        // why the update did nothing. The old-name mutex goes with it, for the same reason.
        //
        // Letting go here rather than relying on the switch below is deliberate: the switch only
        // helps if the version being STARTED understands it, and versions already published do not.
        // Releasing first works whatever we are starting.
        //
        // The gap where nobody holds it is a few milliseconds during which a third copy could
        // start. That needs someone to double-click the exe inside that window, and the cost is the
        // "already running" dialog they would have got anyway.
        // Said out loud before it happens: the bar and this window are both about to vanish and be
        // replaced, and an app that disappears without a word looks like a crash rather than a handover.
        progress?.HandingOver(version);

        ReleaseInstanceMutexes();

        try
        {
            // Belt and braces to the release above: a build that understands this switch will also
            // WAIT for the previous instance rather than trusting the timing (see OnStartup). Both
            // together mean the handover survives a slow shutdown and an old binary alike.
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Arguments = AwaitPreviousSwitch,
            });
        }
        catch (Exception e)
        {
            updating = false;
            progress?.Close();
            ClickTrace.Write($"update {version}: could not start {exe}: {e.Message}");
            // Told only when somebody asked (a progress window is open). An update installing by itself while the user
            // is away says nothing: a dialog would wait for them on a bar they did not touch, and the tray menu still
            // offers the update the ordinary way (InstallWhenAway's failure path puts it there).
            if (progress is not null)
                MessageBox.Show(
                    $"Downloaded to:\n{exe}\n\nbut could not start it:\n{e.Message}\n\nYou can run it yourself.",
                    "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        // Stand down so the new instance can take the mutex, through ExitApp, the ordinary exit path that Restart
        // Deskbar also takes: it gives the screen strips' bands back (the new version docks its own), saves the tasks
        // panel open if it was and gives its strip back, restores every renamed window title, disposes the tray icon,
        // and puts back every window border the focus rings coloured.
        //
        // This used to be a bare Shutdown, in the belief that Shutdown ran that path. It does not: ExitApp is called by
        // name, and Shutdown alone runs none of it. The strips and the tasks panel had been added here by hand; the
        // rings had not, and the cost was Petre's "two windows have a solid line": the 2.5.396 copy left its teal
        // border on an Edge window as it handed over to 2.5.399, and the new copy, which knew nothing of it, drew its
        // own ring on the terminal beside it. ExitApp is the one list of what a leaving copy puts back, so the update
        // cannot fall behind it again. Releasing the mutexes a second time there is harmless (ReleaseInstanceMutexes
        // nulls what it released). The new version takes over the permission cards (task 760a75f5, HandOverPermissions);
        // one older than that sweeps them, as every update did before.
        restarting = true;
        ExitApp();
        EndIfShutdownHangs();
        return true;
    }

    // #125, and it is evidence-driven rather than defensive: a plain process listing turned up
    // `TaskSpaces-1.3.0-win-x64.exe`, started five days earlier, still running, with no window and no
    // tray presence. It did not hold the single-instance mutex -- newer copies started fine -- so
    // whatever went wrong released the mutex and then failed to exit, which points at the Shutdown()
    // above rather than at the handover.
    //
    // An old instance surviving is not merely untidy. Its window monitor, rename ledger and placement
    // sweep all keep running, so two versions write state.json and rename windows against ledgers
    // neither knows about. And it is invisible: the only way to find one is a process list, which is
    // why there could have been several nobody ever noticed.
    //
    // A THREADING timer rather than a DispatcherTimer, because the dispatcher is the suspect. All
    // three candidate causes leave it either blocked or unable to finish -- something keeping it alive
    // after Shutdown, a window mid-close, a modal dialog nobody answered -- and a timer that needs the
    // dispatcher to fire cannot police the dispatcher.
    //
    // Kill rather than Environment.Exit, and the difference is the point: Exit runs finalizers and
    // ProcessExit handlers, so it can block on a lock the stuck thread is holding -- a watchdog that
    // can hang is not a watchdog. Kill needs nothing from managed code.
    //
    // What that skips is the ordinary exit path, which normally restores every renamed window title.
    // The loss is acceptable HERE and nowhere else: this only ever runs when that path has already
    // failed to complete, and the successor re-applies the same renames on its own start. A window
    // wearing a name we gave it is a smaller problem than two instances fighting over it.
    //
    // Five seconds, not one. A working shutdown that is merely slow -- title restoration walks every
    // renamed window, and each write goes to another process -- has to be allowed to finish, or this
    // guard would cause the very thing it prevents.
    //
    // Held in a static field because a Timer nobody references is a Timer the GC may collect before it
    // ever fires.
    static System.Threading.Timer? shutdownWatchdog;

    // When this copy started, for CrashRelaunch's one-minute rule. Taken when the App type is first
    // touched, which is the start of Main, and kept as a tick count so the crash handler has nothing
    // to ask the OS for while the process is failing.
    static readonly long startedAtTicks = Environment.TickCount64;

    // One relaunch per process, whichever handler gets there first. A dispatcher exception that is
    // left unhandled reaches the AppDomain handler as well, and two successors would be one too many.
    static int relaunchClaimed;

    // Starts the next copy after a crash and reports whether it did. Every step is traced, because
    // the only witness to a crash handler is the log it leaves behind.
    static bool RelaunchAfterCrash(Exception? fault)
    {
        if (System.Threading.Interlocked.Exchange(ref relaunchClaimed, 1) == 1)
            return false;

        ClickTrace.Write($"crash: {fault?.GetType().Name}: {fault?.Message}");
        // The next copy reads state.json and tasks.db as it starts, so the last queued save lands first. Bounded:
        // a stuck disk must not stop the relaunch.
        if (saves?.Flush(TimeSpan.FromSeconds(2)) == false) ClickTrace.Write("crash: a save was still waiting after 2 s");
        var lived =TimeSpan.FromMilliseconds(Environment.TickCount64 - startedAtTicks);
        var started = CrashRelaunch.Start(Environment.ProcessPath, lived);
        ClickTrace.Write(started.IsSuccess ? $"crash: started the next copy after {lived.TotalMinutes:N0} min" : $"crash: {started.Error}");

        // With our own successor on its way, WER (where it is switched on) must not start another.
        if (started.IsSuccess)
            CrashRestart.Unregister().TapError(ClickTrace.Write);

        return started.IsSuccess;
    }

    // Starts the copy that waits until windows can be made and tries again, for a start Windows refused a window (task c1e6c1ae).
    // This copy's own arguments are passed on with the attempt counted, so a chain of refused starts ends after
    // RefusedStart.MaxAttempts. Traced like RelaunchAfterCrash, and WER's restart is withdrawn for the same reason.
    static bool StartAgainAfterRefusal()
    {
        var started = RefusedStart.Start(Environment.ProcessPath, Environment.GetCommandLineArgs().Skip(1).ToList());
        ClickTrace.Write(started.IsSuccess ? "refused window: the next copy will try again" : $"refused window: {started.Error}");
        if (started.IsSuccess)
            CrashRestart.Unregister().TapError(ClickTrace.Write);
        return started.IsSuccess;
    }

    // Set once OnStartup has run to its end and the dispatcher has served what it queued (see the end of OnStartup).
    // Before that, a refused window is a failed start, not something to carry on past (the dispatcher handler).
    bool startupFinished;

    // How many refused windows this copy has lived through, for the trace's 1, 10, 100... lines.
    int refusedSurvived;

    static void EndIfShutdownHangs() =>
        shutdownWatchdog = new System.Threading.Timer(
            _ =>
            {
                ClickTrace.Write("shutdown did not complete in 5s; ending the process (#125)");
                System.Diagnostics.Process.GetCurrentProcess().Kill();
            },
            null, TimeSpan.FromSeconds(5), System.Threading.Timeout.InfiniteTimeSpan);

    // Passed by an updating instance to the version it starts. A switch rather than a file or an
    // environment variable because it has to survive exactly one process boundary and nothing else.
    const string AwaitPreviousSwitch = "--await-previous";

    // UseShellExecute is what makes this open a BROWSER rather than trying to execute the string.
    // The url is already known to be http(s) -- UpdateCheck refuses a release whose html_url is
    // anything else -- which matters because it arrived from the network.
    static void OpenReleasePage(ReleaseInfo release) => OpenUrl(release.PageUrl);

    // Whether a browser window is a PWA's rather than a plain browser window: its AppUserModelID, as LinkWindowSource
    // reads it. For the two task-link opens (OpenInOwnWorkspace, OpenUri), which must not take a PWA for the browser.
    static bool IsBrowserAppWindow(WindowInfo window) =>
        Core.Bookmarks.LinkWindowWatch.IsAppWindow(new Core.Bookmarks.BrowserWindowDetails(
            window.ProcessPath, IconCache.Shell.AppIdOf(window.Handle), window.CommandLine));

    // Where a click on a task goes, from the bar's list and the tasks window alike: its workspace, the switch the rows
    // make, and then its Claude session's window (ClaudeTaskActions.Go, Task 9 of
    // docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md: a background session's terminal brought
    // forward or opened, an interactive one's editor window, an ended one resumed first). A Claude task on no workspace
    // goes to its session without moving. It stays synchronous for its callers: the switch happens here, and whatever
    // waits on `claude` runs on and reports through the dispatcher. Without the actions (before they are built), the
    // workspace switch alone, as before.
    Result GoToTask(Core.Tasks.TaskItem task) =>
        claudeActions?.Go(task) ?? (task.WorkspaceId.HasValue ? manager!.Switch(task.WorkspaceId.Value) : Result.Success());

    // Before ClaudeTaskActions exists (a pipe command in the first moments of a start) there is nothing to start with.
    const string ClaudeActionsNotReady = "Claude sessions are not ready yet; try again in a moment.";

    // `task health` in those first moments: no list and no processes, with the reason.
    static Core.Tasks.HealthFacts HealthNotReady() =>
        new(Result.Failure<IReadOnlyCollection<Core.Tasks.ClaudeAgent>>(ClaudeActionsNotReady), DateTimeOffset.Now, Maybe<IReadOnlyList<Core.Tasks.SessionProcess>>.None);

    // The manager's open question as the bar and the panel draw it (task 61e4d143), else its unread answer to the user's
    // message (task 2c5de076), or null while it has neither. A question or answer saved without its time (only a
    // hand-edited state.json can) counts as asked when the manager last looked, else at the manager's start day: a FIXED
    // time, since the bar's shape key holds it and "now" would repaint the list every pass.
    // A PERMISSION QUESTION OF THE MANAGER'S COMES FIRST (task 1e8c8b98): the manager waits on it and does nothing else
    // until the user answers, and the card is on the manager's page, which the line opens. `waiting` is
    // PermissionDesk.OfManager; the oldest question is named, at the time it arrived (fixed, as the shape key needs).
    internal static ManagerAsk? ManagerAskOf(Core.Tasks.ManagerRecord? record, IReadOnlyList<Core.Tasks.PermissionDesk.Pending>? waiting = null) =>
        waiting is [var first, ..]
            ? new ManagerAsk(Core.Tasks.PermissionDisplay.AskLine(first.Request), first.Arrived, Permission: true)
            : ManagerAskOf(record);

    internal static ManagerAsk? ManagerAskOf(Core.Tasks.ManagerRecord? record) => record switch
    {
        { Question: { } question } => new ManagerAsk(question, record.AskedAt ?? FixedTimeOf(record)),
        { Answer: { } answer } => new ManagerAsk(answer, record.AnsweredAt ?? FixedTimeOf(record), Answered: true),
        _ => null,
    };

    static DateTimeOffset FixedTimeOf(Core.Tasks.ManagerRecord record) =>
        record.Since ?? new DateTimeOffset(record.Day.ToDateTime(TimeOnly.MinValue));

    // Whether a window is the manager's terminal, by the one rule the icon, ring, glow and pin share (ManagerSession.IsWindow),
    // read from the window list the app already keeps. A window the list does not know is not the manager's.
    bool ManagerWindowAt(WindowHandle window) =>
        manager?.KnownWindows.Any(w => w.Handle == window && Core.Tasks.ManagerSession.IsWindow(w.ProcessPath, w.Title)) ?? false;

    // THE MANAGER BUTTON AND LINE OPEN THE MANAGER'S PAGE (task 6c4c067f; spec
    // docs/superpowers/specs/2026-11-28-manager-inbox-page-design.md), in the manager's own docked panel beside the tasks
    // panel since task 71aae045 (TasksBoard.ManagerDock.cs), and today's manager is made sure of without a window (Open
    // with attach false: attached to, resumed, started or claimed as the click did before). The terminal is the page's
    // Claude button (task d04cf9f0) and the pipe's
    // `task manager`, both still ManagerActions.Open with its window.
    // Since step 2 of the project assistant design the page is the shown assistant's (App.Assistants.cs, OpenAssistant).
    Result OpenManagerPage() =>
        shownAssistant.HasValue ? OpenAssistant(shownAssistant.Value) : Result.Failure(NoAssistantShown);

    // The manager page's transcript (TasksBoard.ManagerChat): the stored manager's one session, in the manager's folder,
    // running or not by the latest list, its file found as a task session's is (worktree project folders included).
    Core.Tasks.ChatSource ManagerChatSource() =>
        shownAssistant.HasValue ? AssistantChatSource(shownAssistant.Value) : Core.Tasks.ChatSource.Nothing;

    Core.Tasks.ChatSource AssistantChatSource(Guid project) =>
        manager?.State.Assistants?.GetValueOrDefault(project) is { } record && record.Day == DateOnly.FromDateTime(DateTime.Now)
        && claudeSessions is { } sessions && claudeActions is { } actions
            ? Core.Tasks.ClaudeChatSource.Choose(
                [new Core.Tasks.TaskSession(record.SessionId, Core.Tasks.ManagerSession.AssistantFolderIn(AppPaths.NewStateDir, project), DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None)],
                session => actions.StateOf(session.Id), sessions.TranscriptOf)
            : Core.Tasks.ChatSource.Nothing;

    // The bar's usage line now (usage pacing steps 1 and 3): the last reading in words (UsageMeter.Line), with the pace and
    // the count of Deskbar's own work waiting for a slot added once ClaudeSessions is built (UsagePace.WithPace). UI thread.
    // With no reading kept and a last attempt that got none, the line is a faint "5h ?" whose tooltip says why
    // (UsageAttempts.MissingLine, Deskbar-reports #31), without the pace: a pace worked out with no reading says nothing.
    // While the Claude login is dead, its red line goes first (ClaudeSessions.LoginLine, task f106a9d2): the meter's last
    // reading says nothing then, and this is the one place Petre is told.
    Maybe<Core.Tasks.UsageLine> UsageLineNow() =>
        (claudeSessions is { } dead && dead.LoginLine() is { HasValue: true } login ? login : Maybe<Core.Tasks.UsageLine>.None)
        .Or(() => Core.Tasks.UsageMeter.Line(manager!.State.Usage, DateTimeOffset.Now, TimeZoneInfo.Local)
            .Map(line => claudeSessions is { } sessions
                ? Core.Tasks.UsagePace.WithPace(line, sessions.CurrentPace(), sessions.Waiting(), TimeZoneInfo.Local)
                : line)
            .Or(() => Core.Tasks.UsageAttempts.MissingLine(manager.State.Usage, claudeSessions?.LastUsageAttempt, TimeZoneInfo.Local)));

    // The debug dump's "Claude usage meter" section (UsageAttempts.Describe): the reading kept and the last attempt.
    string UsageForDump() =>
        Core.Tasks.UsageAttempts.Describe(manager!.State.Usage, claudeSessions?.LastUsageAttempt, DateTimeOffset.Now, TimeZoneInfo.Local);

    // The VS Code window a Claude session works in, from the session's folder, by the rule the control pipe's `open`
    // and `attention` use to find a caller's window (RemoteControl.CallerOf, EditorFolder.Best), each window offering its
    // current title and the one it had before a rename. Two windows on the same folder are both VS Code, so the first
    // serves. Shared by the bar's icon on a Claude line and by going to an interactive session (ClaudeTaskActions).
    Maybe<nint> SessionWindowOf(string folder) =>
        EditorFolder.Best(folder, EditorTitles())
            .TryFirst()
            .Map(handle => handle.Value);

    IEnumerable<(WindowHandle Window, IEnumerable<string> Titles)> EditorTitles() =>
        manager!.KnownWindows
            .Where(EditorFolder.IsEditor)
            .Select(w => (w.Handle, Titles: manager.OriginalTitle(w.Handle).Map(t => (IEnumerable<string>)[w.Title, t]).GetValueOrDefault([w.Title])));

    // The folders the VS Code windows on a workspace show, by the names their titles carry (EditorFolder.Of). None for
    // no workspace: a window on an unnamed desktop belongs to no task's workspace.
    // The add boxes' "/" list (task 3a872301): the skills Claude Code lists in the folders a task on the workspace, under
    // the parent, would start in (ClaudeTaskActions.NewTaskFolders), through the catalog. Empty while the actions are
    // not built yet.
    Task<IReadOnlyList<Deskbar.Core.Tasks.SkillChoice>> WorkspaceSkillsOf(Maybe<Guid> workspace, Maybe<Guid> parent) =>
        claudeActions is { } actions
            ? skillCatalog.For(actions.NewTaskFolders(workspace, parent))
            : Task.FromResult<IReadOnlyList<Deskbar.Core.Tasks.SkillChoice>>([]);

    // A comment box's "/" list (task 29bdd158, "add /skills support to comments"): the repo's own skills where the task's
    // sessions work (their repos, for worktrees). Everything it offers runs, but it is not all that runs: CommentWaker's
    // knowsSkill also takes a user's or a plugin's skill typed by hand (SkillCatalog.Runs, Deskbar-reports #22). A task
    // with no session lists nothing: a comment on it wakes no session, so a picked skill would run nowhere.
    Task<IReadOnlyList<Deskbar.Core.Tasks.SkillChoice>> TaskSkillsOf(Guid taskId) =>
        tasks?.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is { } task && SessionRepos(task) is { Count: > 0 } repos
            ? skillCatalog.For(repos)
            : Task.FromResult<IReadOnlyList<Deskbar.Core.Tasks.SkillChoice>>([]);

    // A comment box's "@" list (task 3c321bab, ClaudeMentions): @browser and the subagents Claude Code lists where the
    // task's sessions work. A task with no session lists nothing, for TaskSkillsOf's reason: the comment wakes no session.
    Task<IReadOnlyList<Deskbar.Core.Tasks.SkillChoice>> TaskMentionsOf(Guid taskId) =>
        tasks?.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is { } task && SessionRepos(task) is { Count: > 0 } repos
            ? skillCatalog.MentionsFor(repos)
            : Task.FromResult<IReadOnlyList<Deskbar.Core.Tasks.SkillChoice>>([]);

    // The repos a task's sessions work in, latest session first, once each; a session with no folder is left out, as
    // ClaudeStart.Folders leaves it out.
    static IReadOnlyList<string> SessionRepos(Deskbar.Core.Tasks.TaskItem task) =>
        task.Sessions
            .Where(session => session.Folder != "")
            .OrderByDescending(session => session.Joined)
            .Select(session => Deskbar.Core.Tasks.ClaudeStart.RepoOf(session.Folder).TrimEnd('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    // Whether a skill of the task's sessions is one Claude Code runs only when typed (Deskbar-reports #13,
    // ClaudeSkills.UserOnly has why the file is read). The first file found decides (SkillFileOf).
    static bool UserOnlySkillOf(Deskbar.Core.Tasks.TaskItem task, string skill) =>
        SkillFileOf(task, skill) is { HasValue: true } file && Deskbar.Core.Tasks.ClaudeSkills.UserOnly(System.IO.File.ReadAllText(file.Value));

    // The file a skill of the task's sessions is written in, as Claude Code would pick it (ClaudeSkills.SkillFiles): the
    // user's own under ~/.claude, then each session's own folder (a worktree can carry a newer copy) and its repo, latest
    // session first; a plugin's "plugin:skill" in the plugin's install folder. Since Deskbar-reports #22 (task 48275e6a)
    // a comment can run a user's or a plugin's skill too, so those are looked for as well as the repo's. None when no file
    // is found, as for a built-in command.
    static Maybe<string> SkillFileOf(Deskbar.Core.Tasks.TaskItem task, string skill) =>
        Deskbar.Core.Tasks.ClaudeSkills.SkillFiles(skill,
                task.Sessions
                    .Where(session => session.Folder != "")
                    .OrderByDescending(session => session.Joined)
                    .SelectMany(session => new[] { session.Folder, Deskbar.Core.Tasks.ClaudeStart.RepoOf(session.Folder) })
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                ClaudeConfigHome,
                skill.Split(':') is [var plugin, _] ? PluginRootsOf(plugin) : [])
            .FirstOrDefault(System.IO.File.Exists) is { } file ? file : Maybe<string>.None;

    // Where Claude Code keeps the user's own skills, commands and plugins: CLAUDE_CONFIG_DIR when set, as ClaudeTrustFile
    // reads it, otherwise ~/.claude.
    static string ClaudeConfigHome =>
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } dir
            ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    // A plugin's install folders, from Claude Code's own record of them (ClaudeSkills.PluginRoots). None when the record
    // cannot be read: the skill's file is then not found, and the comment goes with the Skill tool request as before.
    static IReadOnlyList<string> PluginRootsOf(string plugin)
    {
        try
        {
            var record = Path.Combine(ClaudeConfigHome, "plugins", "installed_plugins.json");
            return File.Exists(record) ? Deskbar.Core.Tasks.ClaudeSkills.PluginRoots(File.ReadAllText(record), plugin) : [];
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    IEnumerable<string> EditorFolderNamesOn(Maybe<Guid> workspace) =>
        workspace.HasNoValue
            ? []
            : EditorTitles()
                .Where(e => manager!.WorkspaceOf(e.Window).Map(w => w.Id == workspace.Value).GetValueOrDefault(false))
                .SelectMany(e => e.Titles.Select(EditorFolder.Of).Where(f => f.HasValue).Select(f => f.Value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

    // The folder pick window's "Choose a folder..." (Task 9, the window since task 00a32cb6) and the row menu's: Windows'
    // own folder picker; none when Petre cancels. Owned by the pick window while one is open (review): the pick is
    // topmost, and an unowned picker could open behind it when the pick never got activated.
    static Maybe<string> PickClaudeFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the folder to start Claude in" };
        var shown = Current.Windows.OfType<FolderPickWindow>().FirstOrDefault(w => w.IsVisible) is { } pick
            ? dialog.ShowDialog(pick)
            : dialog.ShowDialog();
        return shown == true && dialog.FolderName.Length > 0 ? dialog.FolderName : Maybe<string>.None;
    }

    // Whether a window is on the desktop in front: a window pinned to every desktop is, one on the current desktop is,
    // and any failure to ask counts as no, so a doubt never moves Petre. Shared by the task list's keyboard hand-back
    // and the tasks window's arrival, both of which must never switch desktops.
    // A task window to its task's workspace, then on top and active (TasksBoard.BringTaskWindowForward, Deskbar task
    // 6fd73502: "open them in their own workspaces"). The window is moved to that workspace's desktop when it is not
    // there already, and with `activate` Petre is switched there too, through the manager, landing in this window
    // (WorkspaceManager.SwitchInto: otherwise the arrival's own focus restore activates the workspace's last-used window
    // over it) and counting as his most recent use of the workspace (Win+Ctrl+Tab's order). A task on no workspace, or
    // on one whose desktop is gone (deleted, closed, compatibility mode), goes to the desktop in front, as every task
    // window did before.
    //
    // A NEW WINDOW IS ON NO DESKTOP FOR A MOMENT. The shell places a window a little after it is shown (the trace in
    // TasksBoard.Arrival.cs: "Window is not on any desktop", then "Element not found" for a pin), and a move asked in that
    // moment fails. So a window the shell has not placed yet is asked again, TaskWindowPlaceRetry apart, up to
    // TaskWindowPlaceTries times, and only then moved, switched to, raised and activated. A newer open of the same window
    // replaces a wait in flight. A click on a task whose window is new takes this same path: the window opens on the
    // desktop in front, is moved once placed, and the switch goes with it. (Switching before its first show was tried and
    // never placed it: the window still came up on the old desktop, most likely because the handle was made there before
    // the switch. Worse, the arrival then activated it on the old desktop and Windows went back there. Deskbar task 610dfa99, TasksBoard's NO SWITCH BEFORE A NEW
    // WINDOW'S FIRST SHOW has the numbers.)
    //
    // A move that fails is traced and the window is left where it is, not activated: activating it on another desktop
    // would switch there. A switch that fails is traced and the activation still goes ahead, since activating the window
    // on its desktop makes Windows go there anyway.
    //
    // `activate` false is TasksBoard.ShowTaskWindowHere (Deskbar task 2d3ccb8d, an add box's start until task bb7c200c): the same move and
    // raise but NO switch, a minimized window restored without activation, and the keyboard left where Petre is typing
    // (task 7b17a573: "don't even take me away from my current thread"). A task added on another workspace than the one
    // in front therefore shows its window here for the moment the shell takes to place it, then goes over there.
    //
    // `raise` false is TasksBoard.PutTaskWindowBack (Deskbar task de17bc89, a window reopened at start where it was left):
    // only the move, with no switch, no activation and none of the quiet open's raises, so the windows coming back at a
    // start do not take the keyboard. (One shown on the desktop in front still lands on top there, as any new window
    // does.) Only with `activate` false.
    void BringTaskWindowHere(nint hwnd, Maybe<Guid> workspace) => BringTaskWindowHere(hwnd, workspace, activate: true);

    void BringTaskWindowHere(nint hwnd, Maybe<Guid> workspace, bool activate, int triesLeft = TaskWindowPlaceTries,
        Maybe<Guid> frontAtFirst = default, bool raise = true)
    {
        // A newer open replaces a wait in flight, but keeps a click's activation (review of task 6fd73502): a quiet open
        // of the same window arriving during a click's wait must not quietly drop the click, nor its raise.
        if (taskWindowPlacing.Remove(hwnd, out var waiting))
        {
            waiting.Wait.Dispose();
            activate |= waiting.Activate;
            raise |= waiting.Raise;
        }
        if (!NativeMethods.IsWindow(hwnd)) return;
        var window = new WindowHandle(hwnd);
        if (desktops is { } service)
        {
            // THE DESKTOP IN FRONT WHEN THE OPEN WAS ASKED, kept across the wait (review of task 6fd73502). A retry runs up to
            // two seconds after the click; if Petre has gone to another desktop meanwhile (Win+Ctrl+Tab, a row click), the
            // retry must not switch him back or activate the window, which would take Windows there just the same. It
            // then only puts the window on its workspace and raises it there, as a quiet open does.
            var first = triesLeft == TaskWindowPlaceTries ? service.CurrentDesktop().Map(Maybe<Guid>.From).GetValueOrDefault(Maybe<Guid>.None) : frontAtFirst;
            var movedOn = triesLeft < TaskWindowPlaceTries && first.HasValue
                && service.CurrentDesktop().Map(front => front != first.Value).GetValueOrDefault(false);
            if (activate && movedOn)
            {
                ClickTrace.Write($"task window 0x{hwnd:X}: you went to another desktop during the wait, so it is placed without taking you there");
                activate = false;
            }
            // The task's workspace's desktop when it has one that is live, else the desktop in front.
            var home = HomeDesktopOf(workspace);
            var target = home.IsSuccess ? home : service.CurrentDesktop();
            if (target.IsFailure)
            {
                ClickTrace.Write($"task window 0x{hwnd:X}: no desktop to open on: {target.Error}");
                return;
            }
            // Where the window is: wherever it is wanted when it is pinned to every desktop.
            var pinned = service.IsPinned(window).Match(yes => yes, _ => false);
            var on = pinned ? target : service.DesktopOf(window);
            if (on.IsFailure)
            {
                if (triesLeft > 1)
                {
                    // Not placed by the shell yet: asked again shortly (see the header).
                    var again = Observable.Timer(TaskWindowPlaceRetry)
                        .ObserveOn(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher))
                        .Subscribe(_ =>
                        {
                            // This wait is over: its own entry goes, so the retry below starts with nothing to merge.
                            taskWindowPlacing.Remove(hwnd);
                            BringTaskWindowHere(hwnd, workspace, activate, triesLeft - 1, first, raise);
                        });
                    taskWindowPlacing[hwnd] = (again, activate, raise);
                    return;
                }
                ClickTrace.Write($"task window 0x{hwnd:X}: still on no desktop after {TaskWindowPlaceTries} tries ({on.Error}), left where it is");
                return;
            }
            if (triesLeft < TaskWindowPlaceTries)
                ClickTrace.Write($"task window 0x{hwnd:X}: placed by the shell on try {TaskWindowPlaceTries - triesLeft + 1}");
            if (on.Value != target.Value)
            {
                // Through the manager when there is one, so the tiler hears of the move (a task window tiles, task 4c746a42).
                var moved = manager is { } m ? m.MoveWithoutMemory(window, target.Value) : service.MoveWindow(window, target.Value);
                ClickTrace.Write($"task window 0x{hwnd:X}: moved to {(home.IsSuccess ? "its task's workspace" : "the desktop in front")}: {(moved.IsSuccess ? "ok" : moved.Error)}");
                if (moved.IsFailure) return;
            }
            // Petre goes with it on a click (never on a quiet open): only when the workspace is not already in front.
            if (activate && home.IsSuccess && manager is { } switcher
                && service.CurrentDesktop().Map(front => front != target.Value).GetValueOrDefault(false))
            {
                var switched = switcher.SwitchInto(window, workspace.Value);
                ClickTrace.Write($"task window 0x{hwnd:X}: switched to its task's workspace: {(switched.IsSuccess ? "ok" : switched.Error)}");
            }
        }
        // A window put back at start stays as it opened, minimized if it was, and is not raised again (see `raise`).
        if (!activate && !raise) return;
        if (!activate)
        {
            if (NativeMethods.IsIconic(hwnd))
                _ = NativeMethods.ShowWindowAsync(hwnd, 4 /* SW_SHOWNOACTIVATE */);
            TasksBoard.RaiseToTop(hwnd);
            // RAISED AGAIN ONCE THE KEYBOARD HAS GONE BACK. The add box hands the keyboard back to the window Petre typed
            // from right after the start (FloatingBar.StartAddedTask, GiveTaskKeyboardBack), and activating that window
            // puts it on top of everything, this task window included, which would then open out of sight behind it. So
            // the window is raised once more after the hand-back has had its turn, still without activation (z-order
            // only, which Windows allows a background process, as the bar's own topmost re-assert shows).
            Observable.Timer(TaskWindowRaiseAgain)
                .ObserveOn(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher))
                .Subscribe(_ =>
                {
                    if (NativeMethods.IsWindow(hwnd)) TasksBoard.RaiseToTop(hwnd);
                });
            return;
        }
        TasksBoard.RaiseToTop(hwnd);
        taskWindowActivator.Activate(window);
    }

    readonly WindowActivator taskWindowActivator = new();

    // The wait for the shell to place a just-shown task window (BringTaskWindowHere's header): ten tries 200 ms apart, as
    // the tasks panel's arrival waits (TasksBoard.ArriveTries), since the trace there shows the shell placing a window
    // within a second of its show.
    const int TaskWindowPlaceTries = TasksBoard.ArriveTries;
    static readonly TimeSpan TaskWindowPlaceRetry = TasksBoard.ArriveRetry;

    // The wait in flight for each task window, so a newer open of the same window replaces it rather than running twice,
    // with whether that wait was for a click (Activate), which the replacing open keeps.
    readonly Dictionary<nint, (IDisposable Wait, bool Activate, bool Raise)> taskWindowPlacing = new();

    // The live desktop of the task's workspace (WorkspaceManager.DesktopOfWorkspace), or why there is none: no workspace,
    // no manager, or a workspace whose desktop is gone. The caller then uses the desktop in front.
    Result<Guid> HomeDesktopOf(Maybe<Guid> workspace) =>
        workspace.HasValue && manager is { } owner
            ? owner.DesktopOfWorkspace(workspace.Value)
            : Result.Failure<Guid>("the task is on no workspace");

    // How long after a quiet task window opens it is raised again, past the add box's keyboard hand-back (see above).
    static readonly TimeSpan TaskWindowRaiseAgain = TimeSpan.FromMilliseconds(400);

    // THE MANAGER'S WINDOW ON EVERY DESKTOP (task f171bca6, Petre: "manager terminal window ... should be pinned to the
    // deskbar, like tasks", then "on every desktop" from the choices offered). The manager has no workspace of its own,
    // and its window used to stay on whichever one was in front when it opened; pinned, it is wherever he is, and the bar
    // draws it in the pinned row, the place the tasks panel's own window also lives.
    //
    // Pinned through WorkspaceManager.PinWithoutMemory, never PinWindow, which would also remember the pin by identity,
    // and Windows Terminal's identity is every terminal window's; PinWithoutMemory also tells the tiler, which may have
    // made the window a tile on the workspace it appeared on. The window is the one ManagerSession.IsWindow
    // names (by its title), seen when it appears, when it is retitled (wt can show the window before the title is set)
    // and when it is activated, so a window pinned too early to work ("Element not found" before it is shown, see
    // PinFloatingBar) or unpinned since is pinned again; plus one pass now over the windows already open, for a manager
    // window opened before this copy started. At background priority, after the event's other subscribers: the start's
    // expectation (WorkspaceManager.StartIn) moves a new window onto the workspace in front as it appears, and a move
    // after the pin would undo it.
    void PinManagerWindows(IWindowMonitor monitor)
    {
        void Later(WindowHandle window) =>
            Dispatcher.InvokeAsync(() => PinManagerWindow(window), System.Windows.Threading.DispatcherPriority.Background);

        monitor.Events
            .Where(e => e.Kind is WindowEventKind.Appeared or WindowEventKind.TitleChanged or WindowEventKind.Activated
                        && Core.Tasks.ManagerSession.IsWindow(e.Window.ProcessPath, e.Window.Title))
            .Subscribe(e => Later(e.Window.Handle));

        // The manager's DOCK (task f171bca6, ManagerDock) follows the same window: it docks it once pinned (PinManagerWindow
        // calls Follow), gives the strip back when the window closes, or a few seconds after it is retitled away from the
        // manager's title (a second tab kept it; a quick tab switch back keeps the strip), and reads the user's drags of
        // it: a move snaps back, a resize takes the new width. Disappeared and never Hidden: a hidden window is not a gone
        // one (CLAUDE.md, Traps). The dock is built further down, with the tasks panel, so it is read through the field.
        monitor.Events.Where(e => e.Kind is WindowEventKind.Disappeared).Subscribe(e => managerDock?.Gone(e.Window.Handle));
        monitor.Events
            .Where(e => e.Kind is WindowEventKind.TitleChanged && !Core.Tasks.ManagerSession.IsWindow(e.Window.ProcessPath, e.Window.Title))
            .Subscribe(e => managerDock?.Retitled(e.Window.Handle));
        monitor.Events.Where(e => e.Kind is WindowEventKind.MoveStarted).Subscribe(e => managerDock?.DragStarted(e.Window.Handle));
        monitor.Events.Where(e => e.Kind is WindowEventKind.Moved).Subscribe(e => managerDock?.DragEnded(e.Window.Handle));
        manager!.KnownWindows
            .Where(w => Core.Tasks.ManagerSession.IsWindow(w.ProcessPath, w.Title))
            .Select(w => w.Handle).ToList()
            .ForEach(Later);
    }

    // Pins one manager window when it is not pinned yet. A pin state that cannot be read (a window not shown yet) or a pin
    // that fails is tried again two seconds later, up to five times, besides the window's next event: he is typing in
    // the window, so its next activation may come only after he has switched desktops and left it behind (review
    // finding). A window gone meanwhile fails each try quietly and is then let go.
    const int ManagerPinTries = 5;

    void PinManagerWindow(WindowHandle window, int triesLeft = ManagerPinTries)
    {
        var done = desktops!.IsPinned(window).Bind(pinned => pinned
            ? Result.Success()
            : manager!.PinWithoutMemory(window).Tap(() => ClickTrace.Write($"manager window 0x{window.Value:X}: pinned to every desktop")));
        // Pinned (now or before): the dock takes it (ManagerDock.Follow), and puts it back on its strip on each later event.
        if (done.IsSuccess)
        {
            // A terminal the dock starts following now (the pipe's `task manager`, say) takes the manager's slot, so the
            // docked page closes (task 71aae045, review finding): one manager column, not two. Only on the first follow:
            // every later event of the same terminal comes through here too, and must not close a page opened since.
            if (managerDock is { } dock && !dock.Follows(window)) tasksBoard?.HideManager();
            managerDock?.Follow(window);
        }
        if (done.IsSuccess || triesLeft <= 1) return;
        ClickTrace.Write($"manager window 0x{window.Value:X}: not pinned yet ({done.Error}), trying again");
        var again = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        again.Tick += (_, _) =>
        {
            again.Stop();
            PinManagerWindow(window, triesLeft - 1);
        };
        again.Start();
    }

    bool OnDesktopInFront(nint hwnd) =>
        desktops!.IsPinned(new WindowHandle(hwnd)).Match(pinned => pinned, _ => false)
        || desktops.DesktopOf(new WindowHandle(hwnd)).Bind(on => desktops.CurrentDesktop().Map(front => front == on)).Match(same => same, _ => false);
    // "Report a problem…" from the tray or the bar's menu (ReportWindow, issue #331). It replaced "Save debug dump":
    // the window's View link writes and opens the dump, and Send carries it to us with the user's words.
    //
    // The dump is composed HERE, as the window opens, because this is the moment of the problem: by the time
    // someone has typed what happened, pasted a screenshot and pressed Send, the windows have moved on. A dump that
    // cannot be composed does not stop a report; the report then carries the reason instead.
    //
    // One window at a time, like Settings: a second click brings the open one forward rather than starting a second
    // report and a second dump.
    void ReportProblem()
    {
        if (reportWindow is { IsVisible: true } open)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        var dump = Result.Try(() => DebugDump.Compose(floatingBar, manager!, screenStrips, UsageForDump))
            .Match(text => text, error => $"(the debug dump could not be written: {error})\n");
        reportWindow = new ReportWindow(dump, ReportService.Live());
        reportWindow.Closed += (_, _) => reportWindow = null;
        reportWindow.Show();
    }

    // `deskbar.cmd report <text>|-` (RemoteControl.Report.cs, task c28ed674): the same report, written by the caller
    // (the manager session, usually) and sent at once. The dump is composed here for ReportProblem's reason: this is the
    // moment the user said something went wrong.
    //
    // A window of its own, NOT the one-at-a-time `reportWindow`: the user may be halfway through typing a report of
    // their own, and bringing that one forward would neither send the caller's text nor leave the user's alone. This one
    // shows the send and its outcome, and the user closes it.
    Result<string> SendReport(string text) => Result.Try(() =>
    {
        var dump = Result.Try(() => DebugDump.Compose(floatingBar, manager!, screenStrips, UsageForDump))
            .Match(composed => composed, error => $"(the debug dump could not be written: {error})\n");
        // Shown WITHOUT taking focus (review of task c28ed674): the user is often typing to the manager in its terminal,
        // where Esc interrupts Claude, and the window is topmost with Esc on Cancel. A window that took the keyboard
        // would close on that Esc, and closing cancels the send before anything is saved, so the report would be lost.
        var window = new ReportWindow(dump, ReportService.Live()) { ShowActivated = false };
        window.Show();
        var id = window.SendNow(text);
        ClickTrace.Write($"report: {id[..8]} sent from the command line ({text.Length} characters)");
        return id;
    }, e => $"The report window could not be opened: {e.Message}");

    // `deskbar.cmd report - --session <id>` (Deskbar task 97354d8c): a Claude session reporting a problem it found in
    // Deskbar ON ITS OWN, which the start briefing tells every task session to do. Nobody asked, so unlike SendReport
    // there is no window and no debug dump (SessionReport's header says why). The send starts here, on the UI thread
    // the pipe's requests run on, and is not awaited: its continuation comes back to this thread, where the folded line
    // goes onto the task through TaskService like every other change. The reply carries the report's id at once.
    Result<string> SendSessionReport(string text, Maybe<Guid> taskId) => Result.Try(() =>
    {
        var services = ReportService.Live();
        var report = Core.Reporting.SessionReport.Compose(Core.Reporting.ProblemReport.NewId(), text,
            services.AppVersion, services.WindowsBuild, services.Store, services.Pro);
        _ = Core.Reporting.SessionReport.FileAsync(
            report,
            sent => services.Send(sent, null, CancellationToken.None),
            services.Archive,
            // Written by Deskbar and settled at once: in the task's chat, folded, for the user to open if they want.
            taskId.HasValue && tasks is { } service ? (Func<string, Result>)(line => service.FoldedNote(taskId.Value, line)) : null,
            ClickTrace.Write);
        ClickTrace.Write($"report: {report.Id[..8]} filed by a session ({text.Length} characters)");
        return report.Id;
    }, e => $"The report could not be sent: {e.Message}");

    // Split out for #110's failure path, which has no ReleaseInfo to name a page with: a check that
    // could not be made knows nothing about any release, and the releases page is still the way
    // through. Internal since tiling: the bar's free-tier "Tile windows (Deskbar Pro)" opens the Store page
    // through it too (FloatingBar.Tiling.cs), so the app keeps one way of opening a link.
    internal static void OpenUrl(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            // No browser registered, or the shell refused. Worth saying, because unlike the background
            // check this one happened because the user just clicked something.
            MessageBox.Show($"Could not open the download page:\n{e.Message}\n\n{url}",
                "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // The app's icon, loaded once from the Resource the csproj also stamps into the exe.
    // Public so every window can bind its own Icon to it (Settings, switcher, prompts) without
    // each one re-decoding the file or hardcoding its own path.
    // Assembly-qualified pack URI, matching the window XAML: the short "/Assets/..." form
    // resolves against Application.ResourceAssembly, which only a WPF exe's generated Main
    // sets, so it breaks anywhere the app is loaded as a library (notably under test).
    //
    // DECODED AT 256, and that is the whole of this fix. Petre: "that taskbar icon when i minimize
    // the taskspaces app is kinda small, why?" Measured, rather than guessed at:
    //
    //   frames in deskbar.ico:     16 20 24 32 40 48 64 128 256
    //   what "new BitmapImage(uri)" hands back:  16 x 16
    //
    // A plain BitmapImage takes the FIRST frame of a multi-frame .ico, which is the smallest one, so
    // every window in this app -- including the stand-in that owns the taskbar button while the bar
    // is minimized -- was handing the shell a 16px bitmap to draw at 32 or more. Upscaled 16px art is
    // exactly the "kinda small" look, softened as well as undersized.
    //
    // Asking for a size picks the matching FRAME rather than resampling: DecodePixelWidth 32, 48 and
    // 256 come back as 32, 48 and 256 square. 256 is chosen so one source serves every use the app
    // has -- tray at 16, taskbar at 32 or 40, Alt+Tab larger, and whatever a 200% display asks for --
    // all of them downsampling from real pixels rather than magnifying a thumbnail.
    public static readonly System.Windows.Media.ImageSource AppIcon = LoadAppIcon();

    static System.Windows.Media.ImageSource LoadAppIcon()
    {
        var icon = new System.Windows.Media.Imaging.BitmapImage();
        icon.BeginInit();
        icon.UriSource = new Uri("pack://application:,,,/Deskbar;component/Assets/deskbar.ico");
        icon.DecodePixelWidth = 256;
        icon.EndInit();
        icon.Freeze(); // shared by every window, and a thawed shared bitmap takes thread affinity
        return icon;
    }

    // The exe path of every OTHER running Deskbar app process, for the "already running" dialog
    // (OtherInstance.Describe). Store packaging design, "One machine, one running Deskbar":
    // docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md
    //
    // Every process is looked at, not GetProcessesByName("Deskbar"): the release exe is named after its
    // version (Deskbar-2.1.40-win-x64.exe), so the direct build's process is not called Deskbar, and only
    // the Store and Debug exes are. OtherInstance.IsDeskbarProcessName decides. A path that cannot be read
    // is null rather than an error: an elevated process refuses an unelevated one (Win32Exception), and a
    // process can exit between the listing and the read (InvalidOperationException). The dialog then
    // falls back to the plain sentence.
    static IReadOnlyList<string?> OtherDeskbarExePaths()
    {
        var self = Environment.ProcessId;
        var processes = System.Diagnostics.Process.GetProcesses();
        try
        {
            return [.. processes
                .Where(process => process.Id != self && IsDeskbarProcess(process))
                .Select(ExePathOf)];
        }
        finally
        {
            processes.ToList().ForEach(process => process.Dispose());
        }
    }

    static bool IsDeskbarProcess(System.Diagnostics.Process process)
    {
        try { return OtherInstance.IsDeskbarProcessName(process.ProcessName); }
        catch (InvalidOperationException) { return false; } // exited since the listing
    }

    static string? ExePathOf(System.Diagnostics.Process process)
    {
        try { return process.MainModule?.FileName; }
        catch (Exception) { return null; }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Windows' own SQLite (winsqlite3.dll) for the task store, chosen here and not in Core, which stays free of
        // Windows for the Linux host (Deskbar.Core.csproj says why). Explicit, so the store does not depend on
        // Microsoft.Data.Sqlite finding the bundle by reflection; it ran as SqliteTaskStore's static constructor before.
        SQLitePCL.Batteries_V2.Init();

        // Before anything can start a process: whatever Deskbar starts (a pin, Task Manager, an update) gets
        // the environment of a normal desktop start, not one leaked into Deskbar by whatever started IT.
        LaunchEnvironment.Clean();

        // `Deskbar.exe ctl <command>` never gets here: it is a CLIENT of the running copy, not an app start, and
        // Program.Main answers it before this Application is even made (before the single-instance guard this
        // process would trip, and before WPF loads App.xaml and its theme, which a hook on every prompt paid for).

        // Which Windows this is, said out loud. Windows 11 or Server 2022 (20348) get the whole app; Windows 10 from 2004
        // starts in compatibility mode WITHOUT touching the desktop API (task 86c23055: a Windows 10 PC as a server for
        // Claude sessions, which needs no desktops); older Windows is refused. Checked before the single-instance guard,
        // tracing, the 1.x migration and anything else that touches state, so a refused start leaves the machine exactly
        // as it was. WindowsRequirement holds the cut-offs and wording; the verdict is read where desktops start.
        var support = WindowsRequirement.Check(Environment.OSVersion.Version);
        if (support.IsFailure)
        {
            MessageBox.Show(support.Error, "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }
        withoutDesktops = support.Value == WindowsRequirement.Support.WithoutDesktops;

        // SINGLE INSTANCE, and it must be the very first thing that happens.
        //
        // Petre hit the visible symptom: "TaskSpaces could not register these keyboard
        // shortcuts (another app already owns them)" listing ALL of them. RegisterHotKey is
        // exclusive per chord, and the only thing that would own exactly OUR set is another
        // copy of the app. The failed hotkeys were the least of it though. A second
        // instance also means two tray icons, two rename sweeps fighting over the same
        // windows, two startup placement sweeps, and two processes writing state.json with
        // last-writer-wins -- i.e. silent loss of workspaces or renames.
        //
        // This matters more now than it would have a week ago: the app ships as a portable
        // exe with no installer, so double-clicking it twice is the ordinary mistake rather
        // than an unusual one.
        //
        // "Local\" scopes the mutex to the login SESSION, not the machine: two users on one
        // PC should each get their own instance, since every piece of state this app touches
        // (state.json under %APPDATA%, the HKCU Run key, the user's own desktops) is per-user.
        // Before anything else that could be worth tracing, and it writes only when tracing is on
        // -- so the log's first line always says WHICH switch turned it on, and an empty log means
        // "not recording" rather than "nothing happened". Losing a reproduction to that ambiguity
        // is what put this line here (see ClickTrace).
        ClickTrace.Announce();

        // TWO names since the rename to Deskbar. This one, `Local\Deskbar.SingleInstance`, is the
        // guard every 2.x checks, and the only one the wait below re-creates. The 1.x name,
        // `Local\TaskSpaces.SingleInstance`, is taken as well once this copy has won (see
        // legacyInstance, just after the guard), so a TaskSpaces 1.x started while Deskbar runs still
        // finds the app already running.
        singleInstance = new System.Threading.Mutex(initiallyOwned: true, @"Local\Deskbar.SingleInstance", out var isOnlyInstance);

        // The other half of "restart into the new version" (#71). The old instance starts this one
        // and then shuts down, so for a moment BOTH exist and the mutex is still held by the
        // process on its way out -- which the guard below would report as "Deskbar is already
        // running", leaving the user with the old version and a confusing dialog.
        //
        // So a build started by an update waits for the previous one to let go, instead of giving
        // up on the first try. Only ever with this switch: an ordinary double-click still gets the
        // immediate answer, because there the other instance is not going anywhere.
        //
        // Ten seconds is a shutdown, not a download -- the old instance has already finished
        // fetching by the time it starts this one, and all it has left to do is dispose a tray icon
        // and restore window titles.
        //
        // A copy started by a CRASH waits the same way, for longer. Its predecessor is not shutting
        // down, it is being dumped: LocalDumps wrote two 28 MB dumps four seconds apart on Petre's
        // machine before the process was gone, and the mutex is only released when it is. Sixty
        // seconds is generous for that and still finite, so a predecessor that somehow never dies
        // leaves this copy saying "already running" rather than waiting forever.
        var afterCrash = e.Args.Contains(CrashRelaunch.Switch);
        if (afterCrash)
            ClickTrace.Write("started after a crash: waiting for the previous copy to be gone");

        // The handover from 1.x, before the mutex wait below. That wait no longer covers it: 1.x holds
        // the OLD name and releases it before starting this exe, so the new name is free at once and
        // this copy would migrate the state while 1.x's exit handler is still writing time.json. So a
        // copy started by an update first waits for the process that started it to be gone, bounded
        // at fifteen seconds (RenameMigrator.AwaitParentExit). A 2.x predecessor is waited for the same
        // way, and the mutex loop after it then finds the new name free.
        //
        // The parent's id is resolved here and handed to the wait, so the wait itself can be tested on a
        // process a test starts; ParentProcessId already refuses an id that now names a newer process.
        // Both trace what they found.
        var awaitingPrevious = e.Args.Contains(AwaitPreviousSwitch);
        if (awaitingPrevious)
            RenameMigrator.ParentProcessId(ClickTrace.Write)
                .Tap(parent => RenameMigrator.AwaitParentExit(parent, TimeSpan.FromSeconds(15), ClickTrace.Write));

        if (!isOnlyInstance && (awaitingPrevious || afterCrash))
        {
            var deadline = DateTime.UtcNow.AddSeconds(afterCrash ? 60 : 10);
            while (!isOnlyInstance && DateTime.UtcNow < deadline)
            {
                // Disposed and re-created rather than waited on: this process never owned the
                // mutex, and WaitOne on a mutex owned by a process that dies would hand back an
                // abandoned-mutex exception rather than a clean acquisition.
                singleInstance.Dispose();
                System.Threading.Thread.Sleep(250);
                singleInstance = new System.Threading.Mutex(initiallyOwned: true, @"Local\Deskbar.SingleInstance", out isOnlyInstance);
            }
        }

        if (!isOnlyInstance)
        {
            // Told, not silently exited: a portable exe that appears to do nothing when
            // double-clicked reads as broken, and the icon is easy to miss in a full tray.
            //
            // The first sentence names WHICH copy is running (OtherInstance), so someone with both the Store
            // copy and the direct build set to start with Windows knows which one to untick. Store packaging
            // design, "One machine, one running Deskbar"
            // (docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md).
            MessageBox.Show(
                $"{OtherInstance.Describe(OtherDeskbarExePaths())}\n\nLook for the tiled icon in the notification area, and click it to open Settings.",
                "Deskbar", MessageBoxButton.OK, MessageBoxImage.Information);
            singleInstance = null; // not ours to release
            Shutdown();
            return;
        }

        // The UI thread's stall meter (UiStallMeter, Core's UiStallWatch): with the trace on, a line for every 100 ms or
        // more the thread did not answer, naming what held it. Here, once this copy is THE instance: a second copy on its
        // way out (or waiting for its predecessor in the loop above) would write its own waits into the live instance's
        // log, which carries no pid per line. Still before the state loads below, so the startup's cost is measured.
        if (ClickTrace.On) UiStallMeter.Start(Dispatcher, ClickTrace.Write);

        // The 1.x name, `Local\TaskSpaces.SingleInstance`, held for the rest of the process's life
        // beside the new one. TaskSpaces 1.x checks only this name, and decides on whether it already
        // EXISTS, so holding it is what makes a 1.x started while Deskbar runs say "already running"
        // instead of putting a second bar on screen.
        //
        // Taken AFTER the guard above, not beside the first mutex, so its answer means one thing. By
        // now this copy owns the new name, and any copy on its way out (an update's predecessor, a
        // crashed copy being dumped) has let go of both, so the old name still being held can only be
        // a TaskSpaces 1.x running right now. legacyInstanceOwned keeps that answer for the rename
        // migration; nothing else here acts on it.
        legacyInstance = new System.Threading.Mutex(initiallyOwned: true, @"Local\TaskSpaces.SingleInstance", out legacyInstanceOwned);

        // The rename migration, on the first start of Deskbar after TaskSpaces 1.x (RenameMigration has
        // every rule and its reason). Here, because this is the first moment both of its inputs mean
        // something: this copy owns the new name, so the old name still being held can only be a 1.x
        // running right now; and the parent wait above is over. And before the state store is opened
        // below, because it fills the folder that store reads. In short:
        //
        // - beside a running 1.x, refuse to start: the control pipe exposes no Exit, so the person is
        //   asked to close it. Not on the updater's handshake, where 1.x is the one leaving.
        // - copy (never move) state.json, time.json and last-used.json into the new folder, once, which
        //   means until the new state.json exists (the folder itself may already hold trace.on); the old
        //   folder stays as it is for a rollback. A state.json that cannot be copied is said, not
        //   refused: the app starts without the workspaces and tells the person where they still are.
        // - delete the old taskspaces.cmd shim, so it cannot start the old exe.
        // - swap the Run value TaskSpaces for Deskbar, only from the app and never under DESKBAR_APPDATA.
        //
        // Every step it applies is traced. The refusal releases both mutexes before it goes, like the
        // tray's Exit: this copy owns them, and leaving them to process death would be the one exit path
        // that does not.
        //
        // A relaunch after a crash counts as awaiting its predecessor too (afterCrash, not only the
        // updater's switch). The copy that crashed was a 2.x, which held the old name, so no 1.x can be
        // running; but a dying process may let go of the new name before the old one, and in that gap
        // this copy would win the guard above, find the old name still held, and refuse to start: the
        // crash relaunch would end in "Exit TaskSpaces first" with no TaskSpaces anywhere.
        //
        // Under the Store package the state folder is created first, from outside the package, so the
        // migration's copies and everything after them land in the real %APPDATA%\Deskbar rather than in the
        // package's private copy of it (PackagedStateFolder has the measurement). A no-op everywhere else.
        PackagedStateFolder.EnsureReal(AppPaths.NewStateDir, ClickTrace.Write);
        var renamed = RenameMigrator.Apply(
            AppPaths.Root,
            RenameMigration.Plan(RenameMigrator.Gather(AppPaths.Root, awaitingPrevious || afterCrash, oldMutexHeld: !legacyInstanceOwned)),
            ClickTrace.Write);
        if (renamed.IsFailure && renamed.Error is Refused refused)
        {
            ClickTrace.Write($"rename migration: refused to start ({refused.Message})");
            MessageBox.Show(refused.Message, "Deskbar", MessageBoxButton.OK, MessageBoxImage.Information);
            ReleaseInstanceMutexes();
            Shutdown();
            return;
        }

        // The workspaces did not come across. Said, and then the start goes on: the person keeps a
        // working app and is told where the old state.json is and how to bring it over by hand.
        if (renamed.IsFailure && renamed.Error is StateNotCarried notCarried)
        {
            ClickTrace.Write("rename migration: state.json was not carried across, starting without it");
            MessageBox.Show(notCarried.Message, "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // AFTER the single-instance guard, deliberately: a second copy that is about to tell the
        // user it is already running has no business rewriting where startup points. Only the
        // instance that actually takes ownership gets to claim it.
        StartupRegistration.ReassertIfEnabled();

        // (The Store copy's autostart takeover used to sit here. It now runs once the state has loaded, see
        // TakeOverAutostartIfPackaged below, so a copy that refuses a newer state.json never touches it.)

        // ...and keep Deskbar in Start, pointing at this exe, so it can be started by hand after it stops
        // (StartMenuShortcut). Same owner rule as the Run entry. A failure only costs the shortcut.
        StartMenuShortcut.Ensure().TapError(error => ClickTrace.Write($"start menu: {error}"));

        // ...and the deskbar: protocol, so a task link clicked in a pull request or anywhere else starts this exe with
        // it and the task opens here (task 5016d533, TaskLinkProtocol). Same owner rule; a failure only costs the links.
        TaskLinkProtocol.Ensure().TapError(error => ClickTrace.Write($"task links: {error}"));

        // ...and in the same breath, ask Windows to bring the app back if it DIES. Petre: "maybe you
        // could add a simple monitor job which will start the taskspaces when it dies", and, on the
        // cause, "it usually dies because of memory problems, i guess, but restarting is good" -- which
        // the dumps bear out. See CrashRestart for why this is one call to Windows rather than a
        // watchdog process: a crash and the tray's Exit must not look the same, and only WER knows the
        // difference without us keeping a second piece of state about our own life.
        //
        // Also placed after the single-instance guard, for the same reason the line above is: the copy
        // that bows out is not the copy worth restarting.
        //
        // Traced, not surfaced. A machine where this is unavailable still runs the app perfectly; it
        // simply has to be started by hand, which is where we already were.
        CrashRestart.Register().TapError(error => ClickTrace.Write(error));

        // Last, delete the published exes beside this one that are older than the version it replaced
        // (OldVersions has the rule, and keeps that previous one). After ReassertIfEnabled and
        // StartMenuShortcut.Ensure on purpose: the Run entry (when on) is re-pointed at THIS exe first, and
        // an error there is not caught, so the start ends before this line; the shortcut names this exe too,
        // unless writing it failed, which is only traced. Off the UI thread and silent about failures; only a
        // published build does it.
        OldVersionCleanup.StartIfPublished();

        // Reviewer (fix round 1, Critical, last-ditch backstop): an unhandled exception on
        // the dispatcher thread -- e.g. the ArgumentException a duplicate-name dictionary
        // build used to throw -- otherwise takes the whole process down immediately, with
        // every window still wearing its renamed title. WPF's default behavior for an
        // unhandled dispatcher exception is to terminate the process once this handler
        // returns with e.Handled left false, so this is NOT a crash suppressor: it is the
        // last opportunity to run RestoreAllTitles() -- "leave every window as we found
        // it" -- before that termination happens, plus a MessageBox so the failure isn't
        // silent. e.Handled is deliberately left false: we still want the crash (and its
        // real stack trace/telemetry), just not a window stuck with the wrong title.
        DispatcherUnhandledException += (_, args) =>
        {
            // One exception to "let it die", and it is not ours to fix. WPF's tablet bookkeeping throws
            // when a pen or touch device is removed -- Petre lost the app to it when his spacedesk
            // screen disconnected -- and nothing of ours is on that stack. See KnownWpfFaults for the
            // crash report and the reasoning; the short version is that our state is untouched by it,
            // so dying would cost him every renamed title and the bar itself over a fault in WPF's
            // input plumbing.
            //
            // Traced rather than silent, because a swallowed crash that nobody can see is how an app
            // acquires a reputation for being haunted.
            if (KnownWpfFaults.IsTabletBookkeepingRace(args.Exception))
            {
                ClickTrace.Write($"survived WPF's tablet race: {args.Exception.Message}");
                args.Handled = true;
                return;
            }

            // WINDOWS REFUSED A WINDOW (task c1e6c1ae): the desktop heap is full, and every program on the desktop is
            // being told "not enough memory" when it asks for one. RefusedWindow has the incident and the reasoning.
            if (RefusedWindow.Is(args.Exception))
            {
                var mine = GuiObjects.OfThisProcess();

                // Once the app is up, it carries on without the one window it could not have (a ring frame, a
                // tooltip, a menu). The bar, the strips and the tray icon already exist, and a restart would only
                // meet the same full heap with nothing on screen at all. Counted, and traced at 1, 10, 100... so a
                // heap that stays full all evening is a handful of lines rather than one per second.
                if (startupFinished && RefusedWindow.Survivable(args.Exception, mine))
                {
                    refusedSurvived++;
                    if (refusedSurvived is 1 or 10 or 100 or 1000 or 10000)
                        ClickTrace.Write($"survived refused window #{refusedSurvived} ({mine}): {args.Exception.Message}");
                    // What was refused is most likely a window class name on the processor this thread ran on
                    // (ClassNameSlots, task c5e9b17f): have the slots balanced now, not at the keeper's next turn.
                    ClassNameSlots.BalanceSoon();
                    args.Handled = true;
                    return;
                }

                // Not survivable here: still starting (half a start is worse than none: no bar, or a bar with nothing
                // wired to it), or this copy's own objects are nearly at the quota, a leak a fresh process cures. So
                // titles go back and the next copy is started: at once after a long life (CrashRelaunch), or after
                // RefusedStart's wait when the start itself was refused. Never the message box below: it needs a
                // window too, and in the incident its message loop ran a bar timer that crashed a second time inside it.
                ClickTrace.Write($"refused window {(startupFinished ? $"with this copy near its quota ({mine})" : "while starting")}: {args.Exception.Message}");
                try { manager?.RestoreAllTitles(); }
                catch (Exception restoreFailed) { ClickTrace.Write($"crash: restoring titles threw {restoreFailed.GetType().Name}"); }
                // Read before RelaunchAfterCrash claims the one relaunch: false from it then means "not worthwhile yet"
                // or "could not start", and only then is the waiting successor started, never as a second successor.
                var unclaimed = relaunchClaimed == 0;
                var successor = RelaunchAfterCrash(args.Exception) || (unclaimed && StartAgainAfterRefusal());
                Environment.FailFast(successor
                    ? $"Windows refused Deskbar a window; the next copy will try again: {args.Exception.Message}"
                    : $"Windows refused Deskbar a window: {args.Exception.Message}", args.Exception);
            }

            // Guarded, because the commonest death here is OutOfMemoryException, and a restore that
            // throws inside this handler would skip the relaunch below, which matters more: the
            // successor re-applies every rename on its own start anyway.
            try { manager?.RestoreAllTitles(); }
            catch (Exception restoreFailed) { ClickTrace.Write($"crash: restoring titles threw {restoreFailed.GetType().Name}"); }

            // "taskspaces terminated and didn't restart": start the next copy ourselves, because WER
            // does not on a machine where it is switched off (see CrashRelaunch).
            //
            // Then FailFast rather than letting the exception carry on, and the difference was
            // measured. The fatal exceptions arrive inside a window procedure the kernel called (the
            // 5 Oct one was a tray-menu popup being sized by SetWindowPos), so letting it continue
            // rethrows it through native frames: the process faults a second time with 0xc000041d,
            // writes a second dump, and the event log never gets a stack. FailFast ends it in one step
            // and puts the exception's stack in the Application log (.NET Runtime, event 1025), with
            // the dump still written by LocalDumps.
            //
            // The message box only where no successor was started. A modal dialog while the next copy
            // waits would hold the restart hostage to someone clicking OK, and the bar disappearing
            // and coming back says what happened without one.
            if (RelaunchAfterCrash(args.Exception))
                Environment.FailFast($"Deskbar crashed and started its successor: {args.Exception.Message}", args.Exception);

            MessageBox.Show($"Deskbar hit an unexpected error and must close:\n{args.Exception.Message}",
                "Deskbar", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = false; // let it die -- titles are already restored
        };

        // A crash on any OTHER thread never reaches the dispatcher handler above, so it gets the same
        // relaunch here. Nothing else: the runtime ends the process as soon as this returns, and
        // touching the workspace model from this thread would race the UI thread that owns it. Titles
        // are left as they are, and the successor re-applies them.
        AppDomain.CurrentDomain.UnhandledException += (_, args) => RelaunchAfterCrash(args.ExceptionObject as Exception);

        // %APPDATA%\Deskbar, or the same folder under DESKBAR_APPDATA when that is set (see AppPaths).
        var stateDir = AppPaths.NewStateDir;
        var statePath = Path.Combine(stateDir, "state.json");
        // The theme, before anything below can make a brush (Theme.cs). Paper also puts WPF's own controls (menus, boxes,
        // Settings) in their light look; Midnight leaves them following Windows, as App.xaml says.
        Theme.Set(Theme.InFolder(stateDir));
#pragma warning disable WPF0001 // ThemeMode is marked experimental; App.xaml uses it already.
        if (Theme.IsPaper) ThemeMode = ThemeMode.Light;
#pragma warning restore WPF0001
        // The keep-warm seal's key (Deskbar-reports #63, KeepWarmSeal), beside state.json, before any session is briefed:
        // a session keeps the seal its briefing named across Deskbar's restarts, so the key must outlive this run.
        Core.Tasks.KeepWarmSeal.UseKeyFile(Path.Combine(stateDir, Core.Tasks.KeepWarmSeal.FileName));
        // The trace explains the "Unplaced" row: why a window's desktop could not be resolved.
        // Wrapped in a short memory of each window's desktop and pinned state (PlacementCache): the overview
        // query asks both for every window on every rebuild, and two rebuilds follow each switch, which is
        // where the bar's wait after a click went. Two seconds covers a switch's rebuilds and the burst a
        // window event brings, and is the longest a change made outside this app can go unnoticed.
        // On Windows 10 (withoutDesktops) the service is NoDesktops, so Slions.VirtualDesktop, which initialises itself on
        // its first call, is never reached by anything later either (NoDesktops says why).
        desktops = new PlacementCache(withoutDesktops ? new Core.Abstractions.NoDesktops()
            : new VirtualDesktopService(ClickTrace.On ? ClickTrace.Write : null), TimeSpan.FromSeconds(2));
        monitor = new WindowMonitor(ClickTrace.On ? ClickTrace.Write : null);
        // The activator is what lets a desktop switch put focus back on the window that had it
        // last time you were there (WorkspaceManager.RestoreLastActive). Same WindowActivator
        // the bar's icons use -- one definition of "bring it to me", so a restored window and a
        // clicked one behave identically.
        // Flashing taskbar buttons, so the bar can say which app wants Petre. Its own monitor
        // rather than part of WindowMonitor: a flash is invisible to WinEvents (measured -- a
        // probe hooked every event in both ranges and saw nothing), so this listens to the shell
        // hook instead, which is a different subscription with a different lifetime.
        attentionMonitor = new ShellHookAttentionMonitor();
        // Saves are flushed to the disk off the UI thread from here on (DeferredWrites). A failed write is traced.
        saves = new Core.Persistence.DeferredWrites(Core.Persistence.DurableFile.Write, ClickTrace.On ? ClickTrace.Write : null);
        // The store traces a fallback to state.json.previous, the one sign that the latest file was lost.
        manager = new WorkspaceManager(desktops, monitor, new Win32WindowTitles(),
            new JsonPersistenceStore(stateDir, ClickTrace.On ? ClickTrace.Write : null, UpdateService.RunningVersion, saves.Write),
            activator: new WindowActivator(), screenLayout: new ScreenLayout(), attention: attentionMonitor,
            // #94: which app started this one, so a window opened by another app joins it. Stateless
            // and cheap, asked only when a new window appears.
            processes: new ProcessTree(),
            // ...and a line per decision when tracing is on, because a window that stays put looks the
            // same whether no launcher was found, two workspaces were, or the walk never ran.
            trace: ClickTrace.On ? ClickTrace.Write : null,
            // #105: the ordinal colour band groups windows by the picture they are drawn with, and this
            // is the only layer that knows what that is. A pure read of the icon cache -- no probing, no
            // bitmap creation -- so it is safe to call while an overview is being built, and it answers
            // None for a window whose icon has not arrived yet, which the builder falls back for.
            artworkOf: w => IconCache.ArtworkKeyOf(w.Handle, w.ProcessPath, w.Title) is { } key
                ? key
                : Maybe<string>.None,
            // Task e671709b: a window a hidden Claude session opens goes to its task's workspace. The board is built
            // below, after the manager, so this reads the field when a window appears; before then nothing is placed
            // by session, which only covers the first moment of startup.
            sessionWorkspace: shortId => tasks is { } board ? board.Board.WorkspaceOfSession(shortId) : Maybe<Guid>.None);

        // Voice notes (docs/superpowers/specs/2026-12-12-voice-notes-design.md) read Settings' two settings at the moment a
        // note is turned into words, so a change in Settings applies to the next note without anything being rebuilt.
        Voice.VoiceNotes.Settings = () => (manager.State.VoiceLanguage, manager.State.VoiceKeepRecordings);
        // The microphone (Deskbar task 7387962b) is read when a note starts, and the microphone's right-click menu sets it.
        Voice.VoiceNotes.Microphone = () => manager.State.VoiceMicrophone;
        Voice.VoiceNotes.SetMicrophone = microphone => manager.SetVoiceMicrophone(microphone);
        // ...and the Gemini setting (pull request 2), the same way: which notes Google's Gemini CLI writes down.
        Voice.NoteWriter.Gemini = () => manager.State.VoiceGemini;
        // Recordings left waiting under a box by an earlier run that closed or crashed are swept once, off the UI thread.
        _ = Task.Run(Voice.VoiceNotes.SweepTemp);
        // The stored Claude accounts are listed once at start, off the UI thread (Deskbar task 77bcb706): the list approves
        // the moves between them in .claude.json (ClaudeAccountSwitch.ApproveMoves), so a server that never opens its tray
        // menu still lets a hosted session started as another stored account carry on as the one signed in here. A failure
        // is only traced, inside the list: nothing at start depends on it.
        _ = Task.Run(() => claudeAccounts.List());

        // Time tracking (#53). Its own file beside state.json, because this is the one thing the
        // app stores that grows without bound -- one row per workspace per day, forever -- and
        // mixing it into state.json would mean rewriting all of that on every workspace rename.
        timeTracker = new TimeTracker(new JsonTimeStore(stateDir), new InputActivity(), () => DateTime.Now);

        // The tasks board (docs/superpowers/specs/2026-11-22-tasks-board-design.md), in tasks.db beside state.json, one row
        // per task written only when that task changes (SqliteTaskStore; Deskbar task 3575eca8). The rows go to the disk
        // on the saves thread, as a job of `saves`, so the exits' Flush covers them as it covers the files.
        // A failed load is traced and leaves the board empty, never fatal. The state folder is also where pasted images
        // live (task-images\<task id>\; docs/superpowers/specs/2026-11-24-task-images-design.md).
        // The usage log first (task 3206e543): each wake the ledger keeps is a line of it too, with the task's title (read
        // when the wake is recorded, so the board, built just below, is there by then).
        usageLog = new Core.Tasks.UsageLog(Path.Combine(stateDir, Core.Tasks.UsageLog.FileName), () => DateTimeOffset.UtcNow,
            ClickTrace.On ? ClickTrace.Write : null);
        wakes = new Core.Tasks.WakeLog(Path.Combine(stateDir, Core.Tasks.WakeLog.FileName), () => DateTimeOffset.UtcNow,
            ClickTrace.On ? ClickTrace.Write : null,
            recorded: entry => usageLog.Record(new Core.Tasks.UsageEvent(entry.At, Core.Tasks.UsageEventKind.Wake, entry.TaskId,
                Core.Tasks.UsageEvents.Woke(entry.TaskId
                    .Bind(id => tasks?.Board.Tasks.TryFirst(task => task.Id == id) ?? Maybe<Core.Tasks.TaskItem>.None)
                    .Map(task => ClaudeSessions.LogTitle(task.Title))
                    .GetValueOrDefault(entry.TaskId.HasValue ? $"task {entry.TaskId.Value.ToString()[..8]}" : "the manager"), entry.Reason))));
        tasks = new Core.Tasks.TaskService(new Core.Tasks.SqliteTaskStore(stateDir, ClickTrace.On ? ClickTrace.Write : null, saves.Enqueue),() => DateTimeOffset.UtcNow,
            trace: ClickTrace.On ? ClickTrace.Write : null, filesRoot: stateDir,
            // A repeat's "daily 09:00" is 09:00 on this machine's clock (recurring tasks spec, task 0b78269e), named here
            // rather than left to the default so the choice is visible where the board is made.
            zone: TimeZoneInfo.Local);
        // A status the user's own click or key moves is stamped as his (Deskbar task 7cbffc3d, TaskInputCause).
        tasks.UserActing = TaskInputCause.Watch();
        // The merge-is-enough repositories (Deskbar#1409, Core.Tasks.MergeIsEnough), read fresh from state.json each time,
        // so `repo set` takes effect on the next look with nothing to resubscribe.
        tasks.MergeIsEnoughRepos = () => manager?.State.MergeIsEnoughRepos ?? [];
        // "Close when finished" waits past a turn Deskbar itself paused (Deskbar task 4283d685, TaskBoard.FinishedTurn): the
        // machine-busy pause and the usage reserve live in ClaudeSessions, made later, so it is read at each turn end.
        tasks.TurnPaused = sessionId => claudeSessions?.PausedByDeskbar(sessionId) ?? false;
        // The sort-out session's folder (final review, I1): a session from it on a free task flags that task again when it
        // joins, rejoins or is revived by a poll (TaskService.SortOutsFlagged). Read under AppPaths.NewStateDir, as the
        // pipe's TaskSessionCommands.SortOutFolder and ClaudeTaskActions.StartSortOut read it.
        var sortOutFolder = Core.Tasks.SortOutSession.FolderIn(AppPaths.NewStateDir);
        tasks.InSortOutFolder = folder => Core.Tasks.SortOutSession.InFolder(sortOutFolder, folder);
        tasks.Load().TapError(err => ClickTrace.Write($"tasks not loaded: {err}"));
        // PR COMMENT WATCH: own pull requests recorded before this version become watched threads that only seed at their
        // first look, so comments already on them never flood a session (TaskBoard.SeedOwnPullThreads). Here at start,
        // and again on every IssueWatchPoll tick, which seeds a Done task reopened; nothing to seed writes nothing.
        tasks.SeedOwnPullThreads();
        // Tasks made from a GitHub thread before task d7fe85a5 were titled "GH-12 ...", which names neither the repository nor
        // whether 12 is an issue or a pull request. They get the full name once; after that this finds nothing to do.
        tasks.NameThreadTitles();
        // THE MERGES DESKBAR FOLLOWS OUTLIVE A RESTART (task 425d78cb, Core.Tasks.FollowsFile). A merge in Deskbar's own
        // repository ends in a release that this app updates itself into, usually before the poll that would have woken
        // the merge's session; so the followed merges are taken back here, before the repository watch starts, and saved
        // through the deferred writes (flushed before an update's exit) whenever the list changes. Lives as long as the app.
        var followsPath = Path.Combine(stateDir, Core.Tasks.FollowsFile.FileName);
        tasks.RestoreFollows(Core.Tasks.FollowsFile.Read(followsPath, ClickTrace.On ? ClickTrace.Write : null));
        tasks.FollowsChanged.Subscribe(follows => saves.Write(followsPath, Core.Tasks.FollowsFile.Serialize(follows)));
        // THE RED MAINS OUTLIVE A RESTART TOO (task 53e2e06b, Core.Tasks.RedMainsFile): a main red in another repository
        // stays red through several of these updates, and its waiting tasks must still hear when it is green. Taken back
        // here, before the watch starts, and saved through the same deferred writes whenever a red main changes.
        var redMainsPath = Path.Combine(stateDir, Core.Tasks.RedMainsFile.FileName);
        tasks.RestoreRedMains(Core.Tasks.RedMainsFile.Read(redMainsPath, ClickTrace.On ? ClickTrace.Write : null));
        tasks.RedMainsChanged.Subscribe(reds => saves.Write(redMainsPath, Core.Tasks.RedMainsFile.Serialize(reds)));
        // THE WATCH'S SIGHTINGS OF OPEN PULL REQUESTS OUTLIVE A RESTART TOO (Deskbar-reports #146 and #152,
        // Core.Tasks.WatchMemoryFile): a merge, or the end of a pull request's checks, that happened while Deskbar was off
        // or updating itself is told by the first poll after the start instead of being lost. Taken back here, before the
        // watch starts, and saved through the same deferred writes whenever a pull request or its checks change.
        var watchMemoryPath = Path.Combine(stateDir, Core.Tasks.WatchMemoryFile.FileName);
        tasks.RestoreWatchMemory(Core.Tasks.WatchMemoryFile.Read(watchMemoryPath, ClickTrace.On ? ClickTrace.Write : null));
        tasks.WatchMemoryChanged.Subscribe(pulls => saves.Write(watchMemoryPath, Core.Tasks.WatchMemoryFile.Serialize(pulls)));
        // The deploy checks that went out, from the wake ledger (task f75b93a4): DeployWaits repeats none and retries the rest.
        tasks.WakeEntries = () => wakes!.Entries;
        // SNOOZED TASKS COME BACK BY THEMSELVES (task 6da8d7eb, TaskBoard.WakeDue): once now, for a snooze that ran out
        // while Deskbar was not running, then every SnoozeSweep on the UI thread, where every task change runs. A snooze
        // ends up to that much late, which nobody snoozing for an hour notices; a sweep that finds nothing due saves and
        // redraws nothing. Lives as long as the app, like the other sweeps here.
        // RECURRING TASKS' RUNS START ON THE SAME SWEEP (task 0b78269e, RecurringRunner), and before WakeDue: a task whose
        // run is due is started (which ends its snooze) rather than first woken onto the bar for a sweep, and a skipped
        // occurrence puts it back to sleep before WakeDue could show it. The runner is built further down, with the Claude
        // actions it starts through, so nothing starts a run here: the first run waits for the first sweep, SnoozeSweep
        // (30 seconds) after start-up. By then `claude agents` (read every 15 seconds) has normally answered, so a run
        // still alive from before the restart counts as running; before any answer no run starts at all (the sweep below
        // waits for the list, Deskbar task 91dbb922), rather than ending or skipping a run nothing is known about.
        tasks.WakeDue();
        // A PROJECT'S SNOOZE (Deskbar task c6dc34b6, Core's ProjectSnoozes) runs on the same sweep, after WakeDue: a project
        // whose every-weekend sleep starts puts its tasks to sleep within 30 seconds of Saturday 00:00, a task filed into
        // a sleeping project joins it, and a sleep that ended forgets what it applied.
        if (manager is { } sleepManager) Core.Tasks.ProjectSnoozing.Sweep(sleepManager, tasks, DateTimeOffset.Now, TimeZoneInfo.Local.GetUtcOffset);
        Observable.Interval(SnoozeSweep).ObserveOn(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher))
            .Subscribe(_ =>
            {
                if (claudeActions?.KnowsActivity == true) recurringRunner?.RunDue();
                tasks?.WakeDue();
                if (manager is { } sleeping && tasks is { } board)
                    Core.Tasks.ProjectSnoozing.Sweep(sleeping, board, DateTimeOffset.Now, TimeZoneInfo.Local.GetUtcOffset);
                // A TASK FILED IN THE WRONG WORKSPACE (Deskbar tasks bfa53bb3 and 19b09bce, MisfiledTasks): on the same
                // sweep, move each task whose work belongs in another group of workspaces, once, with a line saying why
                // and a Move back button. A sweep that finds nothing saves and redraws nothing, like WakeDue.
                if (manager is { } workspaces)
                    tasks?.MoveMisfiled(MoveOfferHomes(workspaces.State.Workspaces))
                        .TapError(err => ClickTrace.Write($"misfiled task not moved: {err}"));
            });

        // The goals (goals spec, "Calls made": a file of their own, goals.json, so an older build that drops what it
        // does not know never touches them). Two clocks: the UTC instant for UpdatedAt, and the LOCAL date, which alone
        // decides "this week" and "this month" (Petre's week, wherever UTC midnight falls). A failed load is traced like
        // the tasks' and leaves the goals empty; it touches no task link (nothing prunes them).
        goals = new Core.Goals.GoalService(new Core.Goals.JsonGoalStore(stateDir, ClickTrace.On ? ClickTrace.Write : null), tasks,
            () => DateTimeOffset.UtcNow, () => DateOnly.FromDateTime(DateTime.Now),
            trace: ClickTrace.On ? ClickTrace.Write : null);
        goals.Load().TapError(err => ClickTrace.Write($"goals.json not loaded: {err}"));

        // Spec §Error handling: if the COM API is unrecognized (post-Windows-Update),
        // degrade to listing workspaces with a banner -- never crash, never move windows.
        // On Windows 10 the service is NoDesktops (withoutDesktops, see WindowsRequirement), whose Initialize always fails:
        // compatibility mode, where the server role, the tasks and the control pipe still run, is what Windows 10 gets.
        compatibilityMode = desktops.Initialize().IsFailure;
        if (compatibilityMode)
        {
            // Finding 2 (reviewer, Important): compatibility mode still lists workspaces
            // per spec ("switcher still lists workspaces but shows a compatibility
            // banner") -- it just can't reconcile desktops (there are none to reconcile
            // onto) or start the window monitor (no desktop moves/renames will ever
            // happen, so there's nothing for it to drive). LoadState() alone gives the
            // tray menu and Settings window a read-only view of what's on disk.
            var loaded = manager.LoadState();
            // A newer file must not reach the "empty list" path either: a later Save would overwrite it.
            if (loaded.IsFailure && RefuseNewerState(loaded.Error))
                return;
            loaded.TapError(err => MessageBox.Show(
                $"Deskbar could not load your saved workspaces:\n{err}\n\nStarting with an empty list.",
                "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning));
        }
        else
        {
            // Finding 1 (reviewer, Critical): manager.Start()'s Result used to be discarded.
            // JsonPersistenceStore.Load() deliberately FAILS (rather than degrading to
            // AppState.Empty) when state.json is corrupt, precisely so this call site can
            // tell the difference and refuse to silently overwrite the user's data. If we
            // ignored the failure here, State would stay empty and the very next action
            // that persists (adding a workspace, a window appearing, ...) would happily
            // write that empty state straight over the corrupt file -- destroying whatever
            // was recoverable in it. Instead: back the corrupt file up (rename, never
            // delete), tell the user, and only THEN retry -- the retry succeeds because
            // Load() now sees a missing file, which is the normal "first run" case.
            //
            // ...which is why a first install is decided HERE, before the first Start: no state.json yet (the 1.x
            // rename migration has already run above, so a TaskSpaces user arrives with theirs). A corrupt file that
            // gets backed up below is someone's existing setup, not a first install, and must not be treated as one.
            var firstInstall = !File.Exists(statePath);
            var started = manager.Start();
            if (started.IsFailure)
            {
                var loadError = started.Error;
                // A file stamped by a newer major version is not corrupt: see RefuseNewerState.
                if (RefuseNewerState(loadError))
                    return;
                BackupCorruptState(statePath, loadError);
                started = manager.Start();
                if (started.IsFailure)
                    MessageBox.Show(
                        $"Deskbar failed to start even after backing up state.json:\n{started.Error}",
                        "Deskbar", MessageBoxButton.OK, MessageBoxImage.Error);
            }

            if (firstInstall && started.IsSuccess) SetUpFirstInstall(manager);

            // The Deskbar Pro reminder's start date, stamped on the first start of a build that has the reminder and
            // never moved after (WorkspaceManager.StampProReminderStart), so its two quiet weeks count from today for a
            // new install and an existing one alike. Only after a successful Start, so a failed load never writes it.
            if (started.IsSuccess) manager.StampProReminderStart(DateOnly.FromDateTime(DateTime.Now));

            // The aging icons' stamps from before this restart, then saved every minute (LastUsedFile).
            var lastUsedPath = Path.Combine(stateDir, "last-used.json");
            LastUsedFile.Restore(manager, lastUsedPath);
            var lastUsedSave = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            lastUsedSave.Tick += (_, _) => LastUsedFile.Save(manager, lastUsedPath);
            lastUsedSave.Start();

            // Finding 1(b): monitor.Start() was also unchecked. A failure here means
            // WinEvent hooks never registered -- the app would run silently believing it
            // sees every window when it in fact sees none. Never fatal (v1 can limp along
            // with manual "Refresh" in Settings), but never silent either.
            monitor.Start().TapError(err => MessageBox.Show(
                $"Deskbar: window monitoring is unavailable:\n{err}\n\nRules, auto-renaming and the window list will not update automatically.",
                "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning));

            // Deliberately quieter than the failure above: losing the shell hook costs one
            // decoration on the icons, while losing WinEvents costs the window list itself.
            // Worth a line in the debugger, not a dialog interrupting Petre at startup.
            attentionMonitor.Start().TapError(err =>
                System.Diagnostics.Debug.WriteLine($"Deskbar: notification badges unavailable: {err}"));

            PinManagerWindows(monitor);
        }

        // Both branches above have returned already if state.json was written by a newer major version
        // (RefuseNewerState), so from here on this copy is the one that keeps running.
        TakeOverAutostartIfPackaged();

        // ONE BookmarkOpener for the bar's chips and the pipe's `bookmark open|open-all|list` (ruling R4), so a chip and
        // the command cannot start a bookmark differently (docs/superpowers/specs/2026-11-26-workspace-bookmarks-design.md).
        // Built here, before the pipe, which needs it; the bar is built later and read when a question comes.
        //
        //   Program  DetachedLauncher.StartVerbatim: the bookmark's arguments are ONE string handed to the program as
        //            written (a .lnk's arguments are already a command line), with the package's breakaway when packaged.
        //   App      shell:AppsFolder\<id>, the way a pinned installed app starts (ShellTaskbarPins.LaunchApp).
        //   Link     ProgramStarter with the URL, which is what `deskbar.cmd open` does when no browser is named
        //            (RemoteControl.AsUsual, ruling P14). Not App.OpenUrl: that shows a box about the download page on
        //            failure, and a chip wants the failure back as a Result for the bar's own Report.
        //
        // Which app ids have an open window comes from the bar's cache (FloatingBar.OpenAppIds), read when asked; until
        // the bar exists nothing counts as open, so no App chip is hidden.
        //
        // The last argument watches, after a link is opened, for the browser window it went into, so the chip is drawn
        // open while that window lives (LinkWindowSource, option B). Memory only; it never opens anything itself.
        var bookmarkOpener = new Core.Bookmarks.BookmarkOpener(manager,
            new Core.Bookmarks.BookmarkStarts(
                // No working folder means the exe's own folder, as a pin or Explorer would start it, not Deskbar's.
                Program: (exe, arguments, folder) => Deskbar.Windows.Processes.DetachedLauncher.StartVerbatim(exe, arguments, folder ?? Path.GetDirectoryName(exe))
                    .MapError(error => $"Could not start {Path.GetFileName(exe)}: {error}"),
                // "the app" because the opener puts the bookmark's own name in front of any failure (BookmarkOpener.Named),
                // so a removed app reads "Outlook (PWA): the app is not installed on this PC any more (...)".
                App: appId => Deskbar.Windows.Shell.ShellTaskbarPins.LaunchApp(appId, "the app"),
                Link: url => ProgramStarter.Start(new ProgramLaunch(url, [], null)),
                // A link whose workspace has no browser window opens in a new window of the default browser, placed
                // in that workspace (BookmarkOpener.StartLink, Deskbar-reports #9).
                Browser: ProgramStarter.Start,
                DefaultBrowser: DefaultBrowser.Exe),
            () => floatingBar?.OpenAppIds ?? new HashSet<string>(),
            LinkWindowSource.For(monitor, desktops, Dispatcher, ClickTrace.On ? ClickTrace.Write : null),
            // A new window's AppUserModelID, so an App bookmark that remembers a screen knows its window when it appears
            // (BookmarkOpener.StartApp). Asked only of new windows while such a start is expected, at most 30 s.
            window => IconCache.Shell.AppIdOf(window),
            // An elevated window's exe, so the chip of a bookmark made from it hides while it runs (Deskbar-reports #16,
            // BookmarkRunning.WithExes).
            Deskbar.Windows.Monitoring.WindowInfoFactory.ImagePathOf);
        HealPackagedBookmarks(manager);

        // The remote control: other processes (an agent setting up a worktree, a script) asking this
        // instance to list, create and move. Opened once the manager has loaded state and seen the
        // windows, so the first request is answered from the real picture rather than an empty one.
        //
        // Every request is run on THIS thread through the dispatcher, because the manager is not
        // thread-safe and its virtual-desktop calls are STA COM. InvokeAsync rather than Invoke, so a
        // request queues behind whatever the UI is doing instead of running inline inside it (the
        // bar's rebuild is already guarded against one kind of re-entrancy; this adds no new kind).
        //
        // Opened in compatibility mode too: the listings still answer there, and a move that cannot be
        // made says so, which beats "Deskbar is not running" while its tray icon is in plain view.
        // `bar minimize|restore` goes through the same two methods as the tray's toggle, and asks the
        // same question first: minimizing a bar that is already minimized would raise a second stand-in.
        // Read when a command arrives, not now, because the bar does not exist yet at this point.
        // `start` launches through ProgramStarter, the only place Deskbar starts a program at a caller's request.
        // THE REMOTE LINK (docs/superpowers/specs/2026-12-07-remote-sessions-design.md, plan task 7). Built here, BEFORE the
        // RemoteControl and not after the pipe server, because the RemoteControl takes it as an argument and the pipe only
        // serves what that holds. It runs the server and client ends of the link from the settings (RemoteServer, address,
        // port), keeps the secrets under %APPDATA%\Deskbar\remote protected with DPAPI, and starts nothing visible: with the
        // role off and no pairing it only watches the settings. Disposed in ExitApp, next to the pipe server.
        // The link lives in Deskbar.Hosting with the server role, shared with the Linux host; it reads the settings through
        // WorkspaceHostSettings, the same object RemoteHosting is given below.
        hostSettings = new Remote.WorkspaceHostSettings(manager);
        remoteLink = new Deskbar.Hosting.RemoteLinkHost(hostSettings,
            new Remote.DpapiSecretStore(Path.Combine(AppPaths.NewStateDir, "remote")),
            UpdateService.DisplayVersion, trace: ClickTrace.Write,
            // Sent in this PC's HostInfo when it serves a client, so the client's SSH terminal can run claude.exe by its
            // full path (remote sessions step 7, SshAttach): an SSH logon has no user PATH.
            claudePath: () => Deskbar.Windows.Claude.ClaudeLocator.Find().Match(path => (string?)path, () => null));
        var control = new Core.Control.RemoteControl(manager, visible =>
            floatingBar is not { } bar
                ? Result.Failure("There is no bar to change (compatibility mode).")
                : Result.Success().Tap(() =>
                {
                    if (visible && bar.Minimized) RestoreBar();
                    else if (!visible && !bar.Minimized) MinimizeBar();
                }),
            ProgramStarter.Start,
            // `dump` writes the same file as the menus' "Save debug dump" but opens no window: the caller
            // reads the path from the reply. The bar is read when the command arrives, as above.
            () => DebugDump.Save(floatingBar, manager!, screenStrips, UsageForDump),
            // `open` starts a new window of the default browser in a background workspace (RemoteControl.Open).
            DefaultBrowser.Exe,
            // `version` reports which build answers; "packaged" comes from the Store packaging design's
            // PackageIdentity, which the CI smoke step reads to prove the installed package has identity.
            identity: () => (UpdateService.RunningVersion, Environment.ProcessPath, PackageIdentity.IsPackaged),
            // `find` opens quick find with the words after it typed in. Read when the command arrives: quick find
            // is built later, with the hotkeys, and is missing in compatibility mode.
            showFind: text => quickFind is { } find
                ? Result.Success().Tap(() => find.Show(text))
                : Result.Failure("Quick find is not available in this mode."),
            // `stats detach|attach` are the stats line's menu item and the window's, from outside. Read when the
            // command arrives, as for the bar's toggle: there is no bar in compatibility mode.
            setStatsDetached: detached => floatingBar is null
                ? Result.Failure("There is no bar to change (compatibility mode).")
                : Result.Success().Tap(() =>
                {
                    if (detached) ShowDetachedStats(manager.State.DetachedStats ?? FirstDetachedStatsPlace());
                    else ReturnStats();
                }),
            // `arrange on|off` is the bar's arrange mode, from outside (FloatingBar.Arrange.cs). Read when the command
            // arrives, as for the stats line: there is no bar in compatibility mode.
            setArranging: on => floatingBar is null
                ? Result.Failure("The bar is not running.")
                : floatingBar.SetArranging(on),
            // `tile` is refused in the free tier, as the row menu's item is, unless tiling is free (TilingGate.Free,
            // for now). Entitlement's cached verdict, read when the command arrives, so a licence refresh in between
            // is honoured.
            isPro: () => Core.Tiling.TilingGate.Allowed(Entitlement.Current.IsPro),
            tasks: tasks,
            // `pin-tile` (and its old name `lock-tile`), the icon menu's "Pin here" / "Unpin" (Tiler.Lock.cs). `tiler` is read when the command
            // arrives: requests run on the UI thread after startup, and a copy with no Tiler refuses.
            setTileLocked: (window, on) => tiler?.SetTileLocked(window, on) ?? Result.Failure("Tiling is not running."),
            // `float`, the icon menu's "Float this window" and the arrival label's Undo (Tiler.Float.cs), read the same way.
            setFloating: (window, on) => tiler?.SetFloating(window, on) ?? Result.Failure("Tiling is not running."),
            // `tile-jump <direction>`, the tile shortcuts' twin.
            jumpToTile: JumpToTile,
            // `tasks-window show|hide`, the twin of the bar's "All tasks" and the panel's ×: shows or hides the tasks
            // panel (TasksBoard.Show, Hide). Read when the command arrives: the panel is built later, with quick find,
            // and is missing in compatibility mode.
            setTasksWindow: shown => tasksBoard is { } board
                ? Result.Success().Tap(() =>
                {
                    if (shown) board.Show();
                    else board.Hide();
                })
                : Result.Failure("The tasks panel is not available in this mode."),
            // A caller's folder in its long form (FolderPath): a Claude session can report an 8.3 short path.
            longPath: LongPath.Of,
            // `task open <id>` (task dca4ebeb), the twin of the line menus' "Open in window" (TasksBoard.OpenWindow). Read
            // when the command arrives: the board is built later, with quick find, and is missing in compatibility mode.
            openTaskWindow: task => tasksBoard?.OpenWindow(task.Id) ?? Result.Failure(RemoteControl.TaskWindowUnavailable),
            // `task open <id> --new-workspace` (Deskbar task fdbc8832), the twin of the line menus' "Open in a new workspace"
            // (TasksBoard.OpenInNewWorkspace), read at the command for the same reason.
            openTaskInNewWorkspace: task => tasksBoard?.OpenInNewWorkspace(task.Id) ?? Result.Failure(RemoteControl.TaskWindowUnavailable),
            // `task own-workspace <id>` (Deskbar task 683b662c, TasksBoard.MakeOwnWorkspace), read at the command likewise.
            makeOwnWorkspace: task => tasksBoard?.MakeOwnWorkspace(task.Id) ?? Result.Failure(RemoteControl.TaskWindowUnavailable),
            // `task new-from <url>` (the "Start a Deskbar task" button, App.TaskIssues.cs): started in the background.
            openThreadTask: OpenThreadTask,
            // The button atop a pull request newly put on a task (App.TaskIssues.cs, PullRequestButtons).
            pullRequestRecorded: PullRequestRecorded,
            // `claude-account` (Deskbar task 6ff7038b): the tray's "Claude account" submenu's twin, the same store.
            claudeAccounts: claudeAccounts,
            // `goal ...` and `task goal`, the planner's pipe twins (RemoteControl.Goals.cs).
            goals: goals,
            // `voice-microphone` (Deskbar task 7387962b): the microphones Windows has, listed when the command arrives.
            microphones: Deskbar.Windows.Voice.Microphones.List,
            // `task go|start|open-session` (Task 9), the twins of a line's double-click, "Start Claude on this" and the
            // thread's Open. The actions are built further down, with ClaudeSessions, so each is read when a command
            // arrives; before that `go` is the workspace switch and the other two refuse.
            taskSessions: new TaskSessionCommands(
                // `go` and `open-session` record pipe-go in the wake ledger when they resume a session (WakeLedger).
                Go: task => claudeActions?.Go(task, Core.Tasks.WakeReason.PipeGo) ?? GoToTask(task),
                Folders: task => claudeActions?.Folders(task) ?? [],
                // A refusal for a click-made task waiting for Start is also written on the task (SaidOnTask), here and in the two below.
                Start: (task, folder, model) => claudeActions is { } starting ? starting.SaidOnTask(task.Id, starting.Start(task, folder, model)) : Result.Failure(ClaudeActionsNotReady),
                OpenSession: (task, session) => claudeActions?.OpenSession(task, session, Core.Tasks.WakeReason.PipeGo) ?? Result.Failure(ClaudeActionsNotReady))
            {
                // `task close --stop-claude` (task 37cd7081), the twin of the ticks' "Stop Claude and close".
                StopAndClose = task => claudeActions?.StopAndClose(task) ?? Result.Failure(ClaudeActionsNotReady),
                // `task stop-claude` (task e58a63c4), the twin of the Stop button: ends the turn, keeps the session.
                StopTurn = task => claudeActions?.StopTurn(task) ?? Result.Failure(ClaudeActionsNotReady),
                // `task end-sessions <id> [<session>]` (Deskbar-reports #32), the twin of a session line's End and the menus'
                // "End all sessions (N)": ends the sessions' Claude processes and marks them ended by the user.
                EndSessions = (task, session) => claudeActions?.EndSessions(task, session) ?? Result.Failure<int>(ClaudeActionsNotReady),
                // `task health [<id>]` (Deskbar-reports #37). Built after this, so read when the command comes: until then it
                // answers that the list was not read.
                Health = (() => claudeSessions?.PolledHealth() ?? HealthNotReady(), () => claudeSessions?.FreshHealth() ?? Task.FromResult(HealthNotReady())),
                // `task restart <id> --on <machine|here>` (server-first placement PR 3b), the twin of the menus' "Restart on".
                RestartOn = (task, where) => sessionMover?.Restart(task, where)
                    ?? Result.Failure<string>("Sessions can move to another machine only while the remote link runs."),
                // The command line's form waits for the move's checks, so a refusal is its answer (Deskbar-reports #88).
                RestartOnChecked = (task, where) => sessionMover?.RestartChecked(task, where)
                    ?? Task.FromResult(Result.Failure<string>("Sessions can move to another machine only while the remote link runs.")),
                // `task restart --after-turn` (Deskbar task baf4e710): a session on a server moving itself here.
                RestartAfterTurn = (task, where) => sessionMover?.RestartAfterTurn(task, where)
                    ?? Result.Failure<string>("Sessions can move to another machine only while the remote link runs."),
                // `task start <id> --anyway` and `task hold <id>` (task baf83d68), the line menu's Start anyway and Hold.
                // Its reply says what went (a new session, a waiting start, already working, or queued N behind).
                StartAnyway = (task, folder) => claudeActions is { } starting ? starting.SaidOnTask(task.Id, starting.StartAnyway(task, folder)) : Result.Failure<string>(ClaudeActionsNotReady),
                Hold = (task, untilLimits) => claudeActions?.Hold(task, untilLimits) ?? Result.Failure(ClaudeActionsNotReady),
                // A session's `task subtask` starting the subtask's session (task fa056b2f), and `task start` itself (task
                // 43833985: another session or the manager starting a task put a terminal on Petre's screen): no window,
                // no message box.
                StartQuietly = (task, folder, model) => claudeActions is { } starting ? starting.SaidOnTask(task.Id, starting.Start(task, folder, model, quiet: true)) : Result.Failure(ClaudeActionsNotReady),
                // The manager session's folder, so a call from it is refused close, delete and done (manager session design).
                ManagerFolder = Core.Tasks.ManagerSession.FolderIn(AppPaths.NewStateDir),
                // The sort-out session's folder, its identity (final review, I1): only a session started there hands a task
                // off, and one coming back there on a free task is briefed as the sort-out session.
                SortOutFolder = Core.Tasks.SortOutSession.FolderIn(AppPaths.NewStateDir),
                // `task add --sort-out` and `task sort-out <id>` (final review, I3), the twins of the add boxes' "Sort it out"
                // and the line menus' "Sort it out (again)". The pipe answers at once, so only a refusal before anything
                // launched (a start Task already complete) is its answer; a later failure goes to the task's thread.
                StartSortOut = id => claudeActions?.StartSortOut(id) is { } going
                    ? going.IsCompleted ? going.Result : Result.Success()
                    : Result.Failure(ClaudeActionsNotReady),
                // Whether the task's start is still in flight, for `task hand-off` (final review, M3).
                Starting = id => claudeActions?.Starting(id) == true,
                // The usage investigator's folder, so its SessionStart gets its own line (usage watch step 2), and the
                // pipe's `usage investigate` and `usage alert`, read when the command arrives like the actions above.
                InvestigatorFolder = Core.Tasks.UsageInvestigator.FolderIn(AppPaths.NewStateDir),
                UsageInvestigate = note => usageInvestigations?.Investigate(note) ?? Result.Failure<string>(ClaudeActionsNotReady),
                // `usage audit`: the pipe leaves the panel alone, so the task's page is not opened (open: false).
                UsageAudit = (words, explain) => usageInvestigations?.Audit(words, explain) ?? Result.Failure<string>(ClaudeActionsNotReady),
                // The memory investigator's folder (its SessionStart line, and the gate of `memory stop` and `memory alert`)
                // and the pipe's `memory investigate`, `memory processes` and `memory stop`.
                MemoryInvestigatorFolder = Core.Tasks.MemoryInvestigator.FolderIn(AppPaths.NewStateDir),
                MemoryInvestigate = note => memoryInvestigations?.Investigate(note) ?? Result.Failure<string>(ClaudeActionsNotReady),
                MemoryProcesses = which => memoryInvestigations?.Processes(which) ?? Result.Failure<string>(ClaudeActionsNotReady),
                MemoryStop = (pid, approved, session) => memoryInvestigations?.Stop(pid, approved, session) ?? Result.Failure<string>(ClaudeActionsNotReady),
                // Step 2 of the project assistant design: there is no single manager to alert, so the investigation's task
                // carries its finding, as it does on a machine with no manager (RemoteControl.Usage, RemoteControl.Memory).
                ManagerAlert = (_, _) => Result.Failure("there is no manager session today"),
                // The usage alarm (usage watch step 1, ClaudeSessions.Alarm.cs): `usage-alarm` shows its latest check, and
                // `usage-alarm test <signal>` hands a trip made now to the investigator, as a real trip goes.
                UsageAlarmChecks = () => claudeSessions?.AlarmChecks ?? [],
                // `task costs --window` and `task costs --since <time>` (task 57d6d241): each session's spend in the period,
                // from the usage reckoning's latest sum (ClaudeSessions.SpentSince), so the UI thread reads no transcript.
                Spent = since => claudeSessions?.SpentSince(since) ?? Result.Failure<Core.Tasks.SpentSince>(ClaudeActionsNotReady),
                // The trip holds Deskbar's own work first when its signal is a hold signal (usage watch section 3), so
                // the hold can be tried without a real burst; the reply says both what the investigator did and the hold.
                UsageAlarmTest = signal =>
                {
                    var trip = Core.Tasks.UsageAlarm.Test(signal, DateTimeOffset.UtcNow);
                    var held = claudeSessions?.HoldFor(trip) ?? "";
                    return (usageInvestigations?.Trip(trip) ?? Result.Failure<string>(ClaudeActionsNotReady))
                        .Map(said => held.Length > 0 ? $"{said}; {held}" : said);
                },
                // The hold (ClaudeSessions.Alarm.cs): `usage-hold` says whether it is in force and why, `usage-hold off`
                // lets go of it.
                UsageHoldReason = () => claudeSessions?.HoldReason() ?? Maybe<string>.None,
                UsageHoldOff = () => claudeSessions?.ReleaseHold() ?? Result.Failure<string>(ClaudeActionsNotReady),
                // `machine-busy status` (task c454d19a): the hold now in words.
                MachineBusyNow = () => claudeSessions?.MachineBusyNow() ?? Maybe<string>.None,
                // `remote status` and `remote overflow status` (server-first placement PR 3): this PC against its overflow line.
                PlacementLoad = () => claudeSessions?.PlacementLoad() ?? Core.Remote.ThisPcLoad.Unknown,
                // `cleanup [--dry-run]` starts a sweep and answers at once, `cleanup report` reads the last one, and the
                // overview has its kept-worktrees line (task f3a15645, WorktreeCleanup.cs).
                WorktreeCleanupStart = dry => worktreeCleanup?.Start(dry) ?? Result.Failure<string>(ClaudeActionsNotReady),
                WorktreeCleanupReport = () => worktreeCleanup?.Report() ?? ClaudeActionsNotReady,
                WorktreeKeptLine = () => worktreeCleanup?.KeptLine() ?? Maybe<string>.None,
                // The load and the tasks asked to pause, for `task overview`'s opening lines and `machine-busy status`'s
                // holding list (task 42c36ad7, MachineLoadReport).
                MachineLoadNow = () => claudeSessions?.MachineLoadNow() ?? Maybe<Core.Tasks.MachineLoadNow>.None,
                // A session in the temp folder or a Claude job's tmp folder is a throwaway probe, offered no task and
                // never adopted (task 98a6378a, ThrowawayFolder).
                Throwaway = folder => Core.Control.ThrowawayFolder.Is(folder, Path.GetTempPath(),
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), LongPath.Of),
                // The conversation a background job runs after a /clear, so a cleared session's hooks count as its own
                // (Deskbar tasks a550456f and 5d29f42c, RemoteControl.HookIn).
                JobConversation = Core.Tasks.ClaudeJobFile.Conversation,
                // A session this PC runs for the paired client has no task here: its hooks and task commands go to the
                // client's task (remote sessions step 4, RemoteHosting.Hosted), and its caller polls for the answer.
                Hosted = caller => remoteHosting?.Hosted(caller) ?? Maybe<ControlReply>.None,
                // This PC's own late answers first (LaterReplies, `task restart` waiting for its checks), then the hosted book.
                ProxyWait = ticket => laterReplies.Poll(ticket).Match(answer => answer,
                    () => remoteHosting?.ProxyWait(ticket) ?? Core.Remote.HostedCalls.ForPoll(Core.Remote.HostedCalls.Unknown)),
                // A hosted session's permission questions (plan 2026-12-11-hosted-permission-cards): registered and relayed
                // here when this PC runs the session; shown as copies, and their dialogs led to the page, when this PC is
                // the client.
                RelaysQuestions = session => remoteHosting?.RelaysQuestions(session) ?? false,
                // `remote hosted` (Deskbar task ee0bf0c4): what this PC runs for the paired client, as its bar and panel show it.
                HostedSessions = () => remoteHosting?.View ?? Core.Remote.HostedView.Empty,
                CardsRelayed = session => hostedQuestionMirror?.CardsRelayed(session) ?? false,
                CardsUnsettled = session => hostedQuestionMirror?.CardsUnsettled(session) ?? false,
                // `task manager`, the Manager button's twin (ManagerActions.Open), read when the command arrives.
                Manager = () => ShownAssistant?.Open() ?? Result.Failure(NoAssistantShown),
                // `task manager compact|clear` and `task compact-session|clear-session` (task 3cd6deba), the twins of the
                // manager page's and a session line's Compact and Clear.
                CompactManager = () => ShownAssistant?.Compact() ?? Result.Failure(NoAssistantShown),
                ClearManager = () => ShownAssistant?.Clear() ?? Result.Failure(NoAssistantShown),
                // `task manager inspect` (task 9a61011a), the twin of the manager page's Inspect (ManagerActions.Inspect).
                InspectManager = () => ShownAssistant?.Inspect() ?? Result.Failure(NoAssistantShown),
                // `task manager undock|dock` (Deskbar task 1aae707f), the twins of the page's Undock and Dock.
                UndockManager = project => tasksBoard?.UndockAssistant(project) ?? Result.Failure(ClaudeActionsNotReady),
                DockManager = project => tasksBoard?.DockAssistant(project) ?? Result.Failure(ClaudeActionsNotReady),
                CompactSession = (task, session) => claudeActions?.CompactSession(task, session) ?? Result.Failure(ClaudeActionsNotReady),
                ClearSession = (task, session) => claudeActions?.ClearSession(task, session) ?? Result.Failure(ClaudeActionsNotReady),
                // `task remote-control` (Deskbar task c1c2d155), the twin of a session line's Phone in the task window.
                RemoteControlOn = (task, session) => claudeActions?.RemoteControlOf(task, session) ?? Result.Failure(ClaudeActionsNotReady),
                // `task overview` tells working from idle by the latest list's busy flag (ClaudeTaskActions.Busy).
                Busy = sessionId => claudeActions?.Busy(sessionId) ?? Maybe<bool>.None,
                // Whether a task's holder really runs, before a joining session stands down for it (Deskbar task dc117467).
                Running = sessionId => claudeActions?.Running(sessionId) ?? Maybe<bool>.None,
                // Subtasks: the family text a session reads names each session's transcript file, found the way the
                // keeper finds it (worktree project folders included). Read when a command arrives, like the actions.
                // TranscriptToRead: a hosted session's file is its mirrored copy (remote sessions step 6).
                Transcript = session => claudeSessions?.TranscriptToRead(session) ?? Maybe<string>.None,
                // `task repeat` refuses a folder that is not there (recurring tasks spec, task 0b78269e).
                FolderExists = Directory.Exists,
                // The manager's reply asks for the user's attention unless its window was in front as the turn ended
                // (task 2c5de076, ManagerQuestion.AfterStop). Read on the UI thread, where pipe requests run.
                // Per assistant (step 2): its own terminal in front, or its page showing in the dock.
                ManagerInFront = project => AssistantInFront(project, NativeMethods.GetForegroundWindow())
                    // ...or its page shows in the open tasks panel (task 6c4c067f), where the user reads the answer arrive.
                    || (project.HasValue && project == shownAssistant && tasksBoard?.ManagerPageInFront == true)
                    // ...or the user is in its own window (Deskbar task 1aae707f). Active, not only open: an ordinary window
                    // can lie behind others or on another desktop.
                    || (project.HasValue && tasksBoard?.AssistantWindowInFront(project.Value) == true),
                // "The current task" in the user's message to the manager is the task open in the Inbox (task fcdf47f1,
                // ManagerSession.OpenTaskLine). Read on the UI thread when the prompt hook arrives, like ManagerInFront.
                InboxPage = () => tasksBoard?.OpenInboxPage ?? Maybe<Guid>.None,
                // A keep-warm round's hooks stay out of its way (task c7626c04, RemoteControl.KeptWarm), and `keep-warm
                // status` reads what ClaudeSessions keeps warm.
                KeepWarm = keepWarmDesk,
            },
            // `claude-wait`, the comment waiter registering, and SessionEnd forgetting a session's inbox (a comment wakes
            // its session).
            inbox: commentInbox,
            permissions: PermissionDesk,
            // `tasks-window stats` (task 521d2b07), the twin of the panel's Stats switch: the panel opened on its Stats
            // view (TasksBoard.ShowStats). Read when the command arrives, like setTasksWindow.
            showTasksStats: () => tasksBoard is { } statsBoard
                ? Result.Success().Tap(statsBoard.ShowStats)
                : Result.Failure("The tasks panel is not available in this mode."),
            // `bookmark open|open-all` and `bookmark list`'s running flag: the opener the chips use (built above).
            bookmarks: bookmarkOpener,
            // `report` (task c28ed674): Report a problem… filled in by the caller and sent at once (SendReport).
            fileReport: SendReport,
            // A Stop's set-aside or parked nudge, in the wake ledger (WakeLog above).
            recordWake: wakes!.Record,
            // `usage`'s pace (usage pacing step 3): ClaudeSessions' decision and its waiting work, on the UI thread.
            usagePace: () => claudeSessions is { } paced ? (paced.CurrentPace(), paced.Waiting()) : null,
            // The Stop hook's own nudges stop inside the reserve too (usage pacing step 3).
            automaticWorkStopped: () => claudeSessions?.StopsAutomaticWork() ?? false,
            // Deskbar task 861bbb5a: a priority task's Stop is still nudged then.
            priorityRuns: id => claudeSessions?.PriorityRuns(id) ?? false,
            // `usage`'s dead reckoning (usage pacing step 2): read when the command arrives, since ClaudeSessions is
            // built further down.
            usageEstimate: () => claudeSessions?.Estimate,
            // `usage log` (task 3206e543): the usage log's events, built with the wake ledger above.
            usageEvents: () => usageLog?.Events ?? [],
            // `report - --session` (Deskbar task 97354d8c): a session's own report, sent with no window (SendSessionReport).
            fileSessionReport: SendSessionReport,
            // `usage`'s lastAttempt (Deskbar-reports #31): what the usage meter's last attempt came to.
            usageAttempt: () => claudeSessions?.LastUsageAttempt,
            // `folder` (Deskbar task fa5dee8a), the row menu's Folder submenu: the same two hands the menu uses, read when the
            // command arrives like the actions above. Before the Claude actions exist a folder is stored untrusted, and only
            // the workspace's own is offered, as the menu does then.
            workspaceFolders: new WorkspaceFolderCommands(
                Offered: id => claudeActions?.OfferedFolders(id) ?? manager.State.Workspaces.Where(w => w.Id == id && w.Folder is not null).Select(w => w.Folder!).ToList(),
                Keep: (id, folder) => claudeActions?.KeepWorkspaceFolder(id, folder) ?? manager.SetWorkspaceFolder(id, folder)),
            // `remote ...`: the link built above (docs/superpowers/specs/2026-12-07-remote-sessions-design.md).
            remote: remoteLink,
            // `main-pc this` (App.MainPc.cs, Deskbar task 8875a256): the helper Settings' button uses.
            makeMainPc: () => MakeThisPcMain(manager));
        // A Deskbar that just started holds only the permission questions a restarting copy handed it (task 760a75f5,
        // App.PermissionHandover.cs): those are put back before the pipe serves, and every other slot left from before is
        // deleted, its hook script, if still waiting, ending printing nothing (PermissionDesk).
        ResumePermissions();
        // THE QUESTION CHIME (Deskbar-reports #12, QuestionChimes): Windows' notification sound once when a task starts
        // waiting on the user, while Settings' "Play a sound when a task asks you something" is ticked. It starts watching
        // HERE: after ResumePermissions, so the permission cards a restarting copy handed over are already back and its
        // first look learns them instead of ringing for them, and before the pipe serves, the only way a session can ask,
        // so no question is missed. Lives as long as the app.
        QuestionChimes.Watch(tasks, PermissionDesk, Dispatcher, () => manager.State.QuestionSound,
            ClickTrace.On ? ClickTrace.Write : null);
        // Every five seconds, a question a session's dialog put on its task (a permission, a plan, an MCP request) is
        // settled once the session's transcript shows the dialog was answered in the session (task b310a649,
        // RemoteControl.SettlePrompts), and a dialog question that named the task's page gets the terminal's lead back once
        // its card has left the page (task 28fd8550, RemoteControl.CardsGone). On the UI thread, where the pipe's handler
        // uses the same bookkeeping.
        promptSettle = System.Reactive.Linq.Observable.Interval(Core.Tasks.PermissionKeeper.ExpireEvery,
                new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)))
            .Subscribe(_ => control.SettlePrompts());
        // A COMMENT WAITER ENDS WITH ITS CLAUDE PROCESS (task adccefa9, CommentInbox.Orphans). Every minute, and once soon
        // after the start (a waiter keeps polling through Deskbar's restarts, so the ones whose process ended meanwhile are
        // found then), the .claude files are read OFF the UI thread for waiters whose recorded Claude process is gone, and each
        // is retired ON it, where `claude-wait` registers: so a session resumed in a new process between the look and the
        // delete keeps its fresh waiter (RetireOrphan compares the file first). A retired waiter exits at its next look,
        // within 2 seconds, and stops starting a ping.exe every 2 seconds for as long as the machine runs.
        // The same tick prunes the marks retires leave (task 26b050e2, CommentInbox.PruneRetired) once they are older than any
        // late ask can be, on the UI thread with the registrations that read them.
        // The same tick, still off the UI thread, deletes the answer folders of waiter scripts that were killed before their
        // own `rd` (task 46e9b000, CommentInbox.SweepHoldFolders): never the session's current waiter's, so a script waiting
        // through this very restart keeps its folder.
        orphanSweep = Observable.Timer(TimeSpan.FromSeconds(10), Core.Tasks.CommentInbox.OrphanSweep, System.Reactive.Concurrency.TaskPoolScheduler.Default)
            .Do(_ =>
            {
                if (commentInbox.SweepHoldFolders() is { Count: > 0 } swept)
                    ClickTrace.Write($"comment waiters: {swept.Count} leftover answer folder(s) deleted");
            })
            .Select(_ => commentInbox.Orphans())
            .ObserveOn(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher))
            .Do(_ => commentInbox.PruneRetired())
            // What a retired waiter's inbox still holds goes out by a resume (Deskbar task 9beb03dc, CommentWaker.Orphaned):
            // nothing else would ever look at it again.
            .Subscribe(orphans => orphans.Where(commentInbox.RetireOrphan).ToList()
                .ForEach(orphan =>
                {
                    ClickTrace.Write($"comment waiter of {orphan.SessionId} retired: its Claude process has gone");
                    commentWaker?.Orphaned(orphan.SessionId);
                }));
        // ONE WAY INTO control.Execute (remote sessions step 4, review V2). The pipe used to be the only caller, and its one
        // instance made the calls one at a time. Now the hosted runner (HostedCallRunner) runs a server session's calls too,
        // and two dispatcher operations could nest while COM pumps the queue (the rebuild re-entrancy trap in CLAUDE.md),
        // so both wait on this gate, off the UI thread, before they post to it.
        //
        // `proxy-wait` is the exception (ControlReply.Pending): a hosted session's caller asks it every 150 ms while the
        // paired PC answers, so it is answered here from RemoteHosting's tickets, without the gate, the UI thread or a trace
        // line per poll.
        var controlGate = new SemaphoreSlim(1, 1);
        // A reply that completes later (ControlReply.Later: `task restart` waiting for its move's checks, Deskbar-reports
        // #88). The pipe has one instance, so it never waits for one: it answers Pending with a ticket (LaterReplies, the
        // hosted calls' contract) and the caller's own process polls `proxy-wait` for the answer. A hosted session's call
        // (HostedCallRunner, one call at a time, hooks behind it on a 3 s budget) takes the reply's own immediate answer.
        //
        // A COMMAND HOLDS THE PIPE FOR A SECOND OR TWO AT MOST (Core.Control.PipeHold, Deskbar-reports #110 and #111). A paired
        // server's UI thread stalled for minutes after a hosted start, and the command waiting for it held the pipe's one
        // instance the whole time, so every other caller met "stayed busy". Past its hold the command is answered Pending
        // the same way, and the pipe takes the next client at once; the command runs when the UI thread comes back.
        async Task<ControlReply> RunPiped(IReadOnlyList<string> args)
        {
            // Within answers with the command's own reply when it came in time (a Later one included, opened below), and
            // follows a Later reply to its final answer when it did not.
            var (hold, budget) = Core.Control.PipeHold.For(args);
            var reply = await Core.Control.PipeHold.Within(RunControl(args), hold, rest =>
            {
                ClickTrace.Write($"ctl {ControlArguments.ForTrace(args)}: not run within {hold.TotalSeconds:0} s, answered Pending so the pipe is free");
                return laterReplies.Open(rest, budget);
            }).ConfigureAwait(false);
            if (reply.Later is not { } later) return reply;
            // The late answer's own trace line, so a refusal that comes after "(an answer follows)" shows in the log too.
            _ = later.ContinueWith(done => ClickTrace.Write($"ctl {ControlArguments.ForTrace(args)} -> " +
                (done.IsCompletedSuccessfully ? $"{done.Result.ExitCode} (the late answer)" : "the late answer failed")), TaskScheduler.Default);
            return laterReplies.Open(later, LaterBudget);
        }
        async Task<ControlReply> RunControl(IReadOnlyList<string> args)
        {
            await controlGate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Dispatcher.InvokeAsync(() =>
                {
                    var reply = control.Execute(args);
                    // A hook's JSON (the user's prompt, Claude's last reply) never reaches the trace (ForTrace).
                    ClickTrace.Write($"ctl {ControlArguments.ForTrace(args)} -> {reply.ExitCode}{(reply.Later is null ? "" : " (an answer follows)")}");
                    return reply;
                }).Task.ConfigureAwait(false);
            }
            finally
            {
                controlGate.Release();
            }
        }
        controlServer = new ControlPipeServer(ControlCommandLine.PipeName,
            args => args is [ControlArguments.ProxyWaitVerb, var ticket]
                ? Task.FromResult(laterReplies.Poll(ticket).Match(answer => answer,
                    () => remoteHosting?.ProxyWait(ticket) ?? Core.Remote.HostedCalls.ForPoll(Core.Remote.HostedCalls.Unknown)))
                : RunPiped(args),
            ClickTrace.On ? ClickTrace.Write : null);

        // ...and the fixed path callers use to reach it (see ControlCommandLine.WriteShim for why it is
        // a batch file). Traced, not surfaced: losing it costs the convenience path, not the control.
        //
        // The Store copy points the shim at its execution alias instead (Store packaging design, "The
        // command line under the package": docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md).
        // The alias runs deskbar-cli.exe, which takes the command without `ctl`, and its path does not
        // change across Store updates, while the package's own exe path does and sits in a folder scripts
        // should not name.
        try
        {
            if (PackageIdentity.IsPackaged)
                ControlCommandLine.WriteShim(AppPaths.NewStateDir, PackageIdentity.AliasPath, aliasTarget: true);
            else
                ControlCommandLine.WriteShim(AppPaths.NewStateDir, Environment.ProcessPath ?? "");
        }
        catch (Exception ex) { ClickTrace.Write($"control shim not written: {ex.Message}"); }

        // THE RUNNING MARK (task 10b92dfd, CommentInbox.DeskbarMarkName): this Deskbar's pid and start, kept open in the
        // inbox folder for as long as it runs. A comment waiter waiting inside its client watches it and steps aside
        // within 2 seconds of this process ending, so its client no longer holds this exe's file (an update can clean the
        // old release, a Debug build can be rebuilt), and its script starts it again, through the shim, once a Deskbar
        // holds the mark again. So the mark comes AFTER the shim (review of the branch): a script that saw it first would
        // start its client through the previous exe, which would then stay held. Off the UI thread and retried for as long
        // as it takes (a waiter can hold the file for an instant, and on a restart handover the copy before this one holds
        // it until it exits), since every waiter that stepped aside waits for it. Kept in a field: a collected stream would
        // close the mark.
        _ = Task.Run(async () =>
        {
            var self = new ProcessTree().Of(Environment.ProcessId)
                .Bind(facts => facts.Started is { } started
                    ? Maybe.From(new Core.Tasks.ClaudeProcess(facts.ProcessId, started.ToUnixTimeMilliseconds()))
                    : Maybe<Core.Tasks.ClaudeProcess>.None)
                .Or(() => new Core.Tasks.ClaudeProcess(Environment.ProcessId,
                    new DateTimeOffset(System.Diagnostics.Process.GetCurrentProcess().StartTime).ToUnixTimeMilliseconds()));
            runningMark = await commentInbox.MarkRunning(self.Value, ClickTrace.Write);
        });

        // ...and the Claude Code skill that tells sessions about all of the above (ClaudeSkill), kept in step with the
        // setting now and whenever the state changes, so Settings' checkbox and `claude-skill on|off` take effect at once.
        // The task setting rides along (`claude-tasks on|off`, Settings' box under it): it adds or removes the three
        // task hooks, and only counts while the skill is on (ClaudeHooks).
        //
        // The comment waiter's Stop entry (a comment wakes its session) is written only for a Claude Code known to honour
        // asyncRewake (ClaudeVersion; a build without it would hold its sessions after every turn), so `claude --version`
        // is read first, off the UI thread, and the skill is synced once it answers (a second or so after the start;
        // no answer, or no Claude Code, means no waiter).
        // The permission hook's entry (Allow / Deny from a task's page) rides along the same way: only while its setting is
        // on, and only for a Claude Code at least as new as the one it was measured on (ClaudeVersion.SupportsPermissionHook).
        Observable.FromAsync(() => new Deskbar.Windows.Claude.ClaudeCli().Run(["--version"], null, TimeSpan.FromSeconds(15)))
            // The waiter at a session's start too (task 9884f7ec, ClaudeVersion.SupportsStartWaiter): only on top of the
            // Stop waiter, and only for a build it was measured on.
            .Select(read => (Waiter: read.Map(Core.Tasks.ClaudeVersion.SupportsAsyncRewake).GetValueOrDefault(false),
                PermissionHook: read.Map(Core.Tasks.ClaudeVersion.SupportsPermissionHook).GetValueOrDefault(false),
                StartWaiter: read.Map(Core.Tasks.ClaudeVersion.SupportsStartWaiter).GetValueOrDefault(false)))
            .Catch((Exception _) => Observable.Return((Waiter: false, PermissionHook: false, StartWaiter: false)))
            .ObserveOn(new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)))
            .Subscribe(claude =>
            {
                var waiter = claude.Waiter;
                var startWaiter = waiter && claude.StartWaiter;
                permissionHookSupported = claude.PermissionHook;
                ClickTrace.Write($"claude skill: the comment waiter is {(waiter ? "on" : "off (Claude Code too old, or not found)")}"
                    + $", {(startWaiter ? "also" : "not")} at a session's start");
                ClaudeSkill.Sync(manager.State.ClaudeSkill, manager.State.ClaudeTasks, waiter, manager.State.ClaudePermissions && claude.PermissionHook, startWaiter);
                manager.StateChanged
                    .Select(_ => (manager.State.ClaudeSkill, manager.State.ClaudeTasks, manager.State.ClaudePermissions))
                    .DistinctUntilChanged()
                    .Subscribe(settings => ClaudeSkill.Sync(settings.ClaudeSkill, settings.ClaudeTasks, waiter, settings.ClaudePermissions && claude.PermissionHook, startWaiter));
            });

        // ...and the Windows Terminal profile "Deskbar Claude" (TerminalFragment), which the windows on background sessions
        // open with: the spec ("The setting") installs it while sessions keep tasks and removes it when they stop, and
        // removing it stops nothing that is running. JetBrains Mono when it is installed, Cascadia Mono otherwise; WPF's
        // own list of installed families answers that, by the family name.
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        static bool FontInstalled(string family) =>
            System.Windows.Media.Fonts.SystemFontFamilies.Any(f => string.Equals(f.Source, family, StringComparison.OrdinalIgnoreCase)
                || f.FamilyNames.Values.Contains(family, StringComparer.OrdinalIgnoreCase));
        manager.StateChanged
            .Select(_ => manager.State.ClaudeTasksInEffect)
            .StartWith(manager.State.ClaudeTasksInEffect)
            .DistinctUntilChanged()
            .Subscribe(on => Deskbar.Windows.Claude.TerminalFragment.Sync(on, localAppData, FontInstalled)
                .TapError(err => ClickTrace.Write($"terminal profile not synced: {err}")));

        // Claude Code's own list of live sessions, kept in step with the task board (ClaudeSessions; design
        // docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md): it polls `claude agents --json` while
        // sessions keep tasks, adopts sessions no task knows, resumes the sessions of open tasks that stopped running
        // (unless Settings' resume box is off) and starts a session from a task. Built here rather than beside the task
        // service because its first read adopts sessions onto the workspaces of the editor windows showing their
        // folders, which needs the state loaded and the window monitor running. Its answers land on this thread (the
        // scheduler below posts to the dispatcher); the `claude` calls themselves run on the thread pool.
        //
        // An adopted session lands on the workspace of the VS Code window showing its folder, by the rule `task new`
        // uses (RemoteControl.CallerOf): the editors whose title names the folder, and only when they all live in ONE
        // workspace. Several workspaces, or no such window, fall back on the workspace of the latest task worked on in
        // the session's repo (RepoWorkspace.Latest, task f905b1a7), as `task new` does; only when that is none too is
        // the task left free.
        // Claude Code's config folder: CLAUDE_CONFIG_DIR when set (Claude Code moves its whole state there, transcripts
        // included, which "no transcript" in WaitingAtStart, Deskbar-reports #32, depends on), else %USERPROFILE%.claude.
        var claudeHome = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        // Every resume these sessions run (the keeper's, a comment's wake, a move back to this PC) that Claude Code refuses
        // as untrusted writes the folder's yes again and retries once (TrustRetryingCli, task 528da72f). So does a start in the
        // two investigators' own folders, which Deskbar makes itself (Deskbar-reports #200); every other start passes through.
        // Around it, a start's or resume's message too long for a command line goes through a file (LongMessageCli, Deskbar-reports #178).
        claudeSessions = new ClaudeSessions(tasks!, manager,
            new LongMessageCli(new TrustRetryingCli(new Deskbar.Windows.Claude.ClaudeCli(),
                    folder => Deskbar.Hosting.ClaudeTrustFile.Accept(Deskbar.Hosting.ClaudeTrustFile.DefaultPath, folder),
                    ClickTrace.On ? ClickTrace.Write : null,
                    // Exactly these two folders, not anything under them: both starts pass FolderIn's own text.
                    own: folder => folder.Equals(Core.Tasks.MemoryInvestigator.FolderIn(AppPaths.NewStateDir), StringComparison.OrdinalIgnoreCase)
                        || folder.Equals(Core.Tasks.UsageInvestigator.FolderIn(AppPaths.NewStateDir), StringComparison.OrdinalIgnoreCase)),
                AppPaths.NewStateDir, ClickTrace.On ? ClickTrace.Write : null),
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            folder => (EditorFolder.Best(folder, manager.KnownWindows
                    .Where(EditorFolder.IsEditor)
                    .Select(w => (w.Handle, Titles: manager.OriginalTitle(w.Handle).Map(t => (IEnumerable<string>)[w.Title, t]).GetValueOrDefault([w.Title]))))
                .Select(handle => manager.WorkspaceOf(handle))
                .ToList() is { Count: > 0 } places && places.All(p => p.HasValue) && places.Select(p => p.Value.Id).Distinct().Count() == 1
                    ? places[0].Value.Id
                    : Maybe<Guid>.None)
                .Or(() => Core.Tasks.RepoWorkspace.Latest(tasks!.Board, folder, id => manager.State.Workspaces.Any(w => w.Id == id))),
            claudeHome,
            trace: ClickTrace.On ? ClickTrace.Write : null,
            // A Done task's session is stopped only while no window of Deskbar's is attached to it (task 87f899ad); a
            // Closed task's is stopped regardless, and the stop closes its window (task 8556944b, SessionKeeper.Stops).
            windowOpen: task => ClaudeTaskActions.HasWindow(manager, task),
            // The manager session is Petre's to start, resume and stop: the keeper leaves it alone.
            managerFolder: Core.Tasks.ManagerSession.FolderIn(AppPaths.NewStateDir),
            // A probe in the temp folder or a job's tmp folder is never adopted (task 98a6378a), by the same rule the
            // hooks use (RemoteControl's Throwaway above): since task a1ebbf15 a background session is adopted without
            // its hooks' word, so the keeper asks the folder itself.
            throwaway: folder => Core.Control.ThrowawayFolder.Is(folder, Path.GetTempPath(),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), LongPath.Of),
            // Nor a session this PC runs for the paired client (remote sessions step 3, RemoteHosting.IsHosted).
            hosted: agent => remoteHosting?.IsHosted(agent) ?? false,
            // A task whose repo runs its sessions on the paired server starts there (HostedStarts.Take).
            // Server-first placement PR 3: every start is placed (HostedStarts.Take, SessionPlacement in Core); `clicked` is his own Start.
            toServer: (task, folder, model, clicked, here) => hostedStarts?.Take(task, folder, model, clicked, here) ?? Maybe<Task<Result<string>>>.None,
            // Every resume first retires the session's comment waiter, which can outlive the session's process and
            // swallow the next comment (task daeaa26c, CommentInbox.Retire).
            retireWaiter: commentInbox.Retire,
            // Task 2eeb5589: a session stopped on a usage limit is restarted once the limit resets even with its window
            // open, which the restart closes, so not while Petre is at that window: it is in front AND there was keyboard
            // or mouse input in the last two minutes. A window merely left in front of an idle machine (he walked away
            // after reading the limit's message) does not hold the restart back, or the session would wait for him as it
            // did before this task. The window is opened again on the woken session. claudeActions is built below; a
            // restart cannot answer before.
            windowInFront: task => new InputActivity().SinceLastInput() < TimeSpan.FromMinutes(2)
                && ClaudeTaskActions.WindowInFront(manager, task, new WindowHandle(NativeMethods.GetForegroundWindow())),
            reopenWindow: (task, agent) => claudeActions?.Reopen(task, agent),
            // Starts, the keeper's resumes and a click's resume, in the wake ledger (WakeLog above).
            recordWake: wakes!.Record,
            // Task c7626c04: waiting sessions' caches kept warm, the desk shared with the hooks, and the inbox a round
            // reaches a live, idle session through.
            keepWarm: keepWarmDesk,
            inbox: commentInbox,
            // Its state across a restart (KeepWarmSaved), beside state.json, so DESKBAR_APPDATA moves it too.
            keepWarmFile: Path.Combine(AppPaths.NewStateDir, Core.Tasks.KeepWarmSaved.FileName),
            // The waiting starts' folders across a restart (WaitingStartsSaved, task 6ea4e6fb), beside state.json too.
            waitingStartsFile: Path.Combine(AppPaths.NewStateDir, Core.Tasks.WaitingStartsSaved.FileName),
            // Usage watch step 2: a usage investigator Deskbar stopped while its question is up is not resumed by the
            // keeper; Petre's answer resumes it (UsageInvestigations.Resting, InvestigationKeeper's stop). The memory
            // investigator rests the same way over its own records.
            leaveAlone: taskId => Core.Tasks.UsageInvestigations.Resting(manager.State.UsageInvestigations ?? [], tasks!.Board, taskId)
                || Core.Tasks.UsageInvestigations.Resting(manager.State.MemoryInvestigations ?? [], tasks!.Board, taskId)
                // The usage audit's explainer rests the same way once its question is up (UsageInvestigationActions.Audit.cs).
                || Core.Tasks.UsageInvestigations.Resting(manager.State.UsageExplainers ?? [], tasks!.Board, taskId),
            // Task d425527d: each new task is sorted into the open ones by a cheap triage call (ClaudeSessions.Triage.cs).
            triageNewTasks: true,
            // Task f3a15645: a Closed task's repos are swept for worktrees it left behind (worktreeCleanup is built just below).
            repoClosed: repo => worktreeCleanup?.Trigger(repo),
            // Task e139c2a4: Stop and "Stop and send" press a real Esc through a hidden `claude attach` (ClaudeTerminal),
            // and fall back to `claude stop` and a resume only when that cannot be done.
            terminal: new Deskbar.Windows.Claude.ClaudeTerminal(ClickTrace.On ? ClickTrace.Write : null))
        {
            // End and End all sessions (Deskbar-reports #32, ClaudeSessions.End.cs): the Claude processes still running a
            // session the user ended are killed, found by their command lines when the list gives no process id.
            EndProcesses = SessionProcesses.End,
            // `task health` (Deskbar-reports #37, ClaudeSessions.Health.cs) finds the processes that run sessions the same way.
            RunningProcesses = SessionProcesses.Running,
        };

        // A switch from the "Claude account" submenu or `deskbar.cmd claude-account use` (Deskbar task c8971750): the usage
        // meter drops the old account's figures and reads the new one's at once, not at the next poll. Forced, because the
        // switch's write can land within the file system's time stamp of the last look. On the UI thread, where
        // ClaudeSessions lives; it lasts as long as the app, as claudeAccounts does.
        claudeAccounts.Switched
            .ObserveOn(new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)))
            .Subscribe(_ => claudeSessions?.AccountMayHaveChanged(force: true));

        // HOW A HIDDEN SIGN-IN ENDED (Deskbar task 69214298, ClaudeAccountSwitch.SignInAnother): with no terminal left open,
        // this box is where the user reads it, the account now signed in or claude.exe's reason. On the UI thread.
        // DefaultDesktopOnly: the browser has the foreground when the sign-in ends, and Windows keeps a background tray
        // app's plain box behind it; this one comes to the front (review of the branch).
        claudeAccounts.SignInEnded
            .ObserveOn(new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)))
            .Subscribe(ended => ended.Match(
                account => MessageBox.Show($"Claude Code is signed in as {account}. New sessions use it, and sessions stopped on an expired login resume within a few minutes.",
                    "Deskbar", MessageBoxButton.OK, MessageBoxImage.Information, MessageBoxResult.OK, MessageBoxOptions.DefaultDesktopOnly),
                error => MessageBox.Show(error, "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning, MessageBoxResult.OK, MessageBoxOptions.DefaultDesktopOnly)));

        // DESKBAR REMOVES THE WORKTREES CLOSED TASKS LEFT BEHIND (Deskbar task f3a15645, WorktreeCleanup.cs): a sweep 10
        // minutes after start, every 6 hours, and whenever ClaudeSessions announces a Closed task's repos (repoClosed above),
        // unless `deskbar.cmd worktree-cleanup off`. Built here because it reads the sessions' transcripts and the latest agent
        // list from claudeSessions; `cleanup` and `task overview` reach it through the TaskSessionCommands lambdas.
        worktreeCleanup = new WorktreeCleanup(tasks!, () => manager.State.WorktreeCleanup, new Deskbar.Windows.Claude.GitCli(),
            claudeSessions.TranscriptOf, () => claudeSessions.LiveAgents,
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            claudeHome, ClickTrace.On ? ClickTrace.Write : null);

        // THIS PC RUNS SESSIONS FOR THE PAIRED CLIENT when the client asks (remote sessions step 3, RemoteHosting): it
        // takes the link's StartHosted, and after each poll of claudeSessions sends the client its records.
        // The server role lives in Deskbar.Hosting, shared with the Linux host (design 2026-12-12-linux-session-host): it reads
        // this app's settings through WorkspaceHostSettings and compares folders by Windows' rules (HostPaths.Windows).
        remoteHosting = new Deskbar.Hosting.RemoteHosting(hostSettings,
            Deskbar.Core.Control.HostPaths.Windows(Deskbar.Windows.Control.LongPath.Of), remoteLink!,
            // Its starts do not go through claudeSessions' CLI, so they get the file for a long message here: the resume of a
            // session moved to this PC carries the words it had not read (LongMessageCli, Deskbar-reports #178).
            new LongMessageCli(new Deskbar.Windows.Claude.ClaudeCli(), AppPaths.NewStateDir, ClickTrace.On ? ClickTrace.Write : null),
            new Deskbar.Windows.Claude.GitCli(), Path.Combine(AppPaths.NewStateDir, "remote"), claudeSessions.LiveRead,
            claudeSessions.BusyHold, ClickTrace.Write,
            // Its rows say whether its permission card is in effect, so the client knows a hosted dialog's card will come.
            relaysCards: () => manager.State.ClaudePermissionsInEffect && permissionHookSupported,
            // And carries out the client's comments, stops and ends for those sessions (remote sessions step 5, part A),
            // on the UI thread where ClaudeSessions lives (HostedSessionActs).
            act: new Remote.HostedSessionActs(claudeSessions, commentInbox,
                work => Dispatcher.InvokeAsync(work).Task.Unwrap(), SessionProcesses.End,
                // Deskbar task a1580e20: an answer the client's person picked for a dialog on a hosted session's screen is
                // pressed here as this PC presses one for its own sessions (ScreenPresser).
                new ScreenPresser(claudeSessions.ReadScreenText, (shortId, folder) => Deskbar.Windows.Claude.ClaudeAttach.Open(shortId, folder)),
                // Deskbar task c1c2d155: Remote Control turned on in a hosted session here, through the same hidden attach,
                // unless its job's state.json already names a bridge.
                (shortId, folder) => Deskbar.Windows.Claude.ClaudeAttach.Open(shortId, folder),
                shortId => Core.Tasks.SessionRemoteControl.BridgeLinkOf(Path.Combine(ClaudeConfigHome, "jobs"), shortId),
                ClickTrace.Write).Carry,
            // The memory under each Claude session, for this PC's own list of what it runs for the client (Deskbar task
            // ee0bf0c4): claude and every process it started, read every half minute on the pool while one runs.
            sessionMemory: SampleSessionMemory,
            // The client's task pictures are written under this PC's task-images, where its sessions' Read rule reaches,
            // and the client's paths to them rewritten to these copies (remote sessions design, "Pictures").
            picturesFolder: AppPaths.NewStateDir,
            // And refuses a start once this PC has its cap of Claude sessions in a turn, its own and hosted ones (server-first
            // placement PR 2), counted as the local cap counts them.
            sessionsInTurn: () => claudeSessions.SessionsInTurn(),
            // And reads, for each of them, what this PC's keep-warm judges by (part B: the client decides, ClaudeSessions.Hosted.cs).
            warmth: claudeSessions.WarmthOf,
            // And this PC's own machine-busy state, so the client pauses them while THIS PC is busy (part B).
            load: claudeSessions.LoadNow,
            // And shares those sessions' transcripts with the client (remote sessions step 6): found here as the keeper finds
            // a session's file (worktree project folders included). TranscriptOf is safe off the UI thread (CutOff calls it
            // from the pool too), and a hosted session is not Hosted on THIS PC's task list, so it is really looked for.
            transcriptOf: (sessionId, folder) => claudeSessions.TranscriptOf(
                new Core.Tasks.TaskSession(sessionId, folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None)),
            // And takes a session moved here from another machine (server-first placement PR 3b, "Restart on"): its staged
            // transcript goes where this PC's Claude Code reads it for the folder the start prepared, then it is resumed.
            transcriptPathFor: (sessionId, folder) => Core.Tasks.ClaudeTranscript.PathOf(claudeHome, folder, sessionId),
            // And runs a hosted session's question's command here, headless, when the client's Run button sends it (PR 3b).
            run: new Remote.HostedCommandRuns(
                () => new Deskbar.Core.Tasks.RunTools(Deskbar.Windows.Claude.ToolLocator.PowerShell(), Deskbar.Windows.Claude.ToolLocator.GitBash()),
                ClickTrace.Write).Run,
            // And says why each ended one ended (Deskbar task 16e20e78): its background job's own record under Claude Code's
            // config folder, jobs\<short id>\state.json, read on the pool with the rows.
            outcomeOf: shortId => Core.Remote.HostedOutcome.Of(Path.Combine(ClaudeConfigHome, "jobs"), shortId),
            // And tells a session waiting on a question at its start from an ended one (Deskbar task d077ef48,
            // HostedBook.Seen): when its job began, the job folder's creation time. The short id is checked to be a plain
            // name, since it came from a process's output and becomes part of a path. In UTC, as the transcript's write time is
            // read (RemoteHosting.TranscriptWritten), so a daylight-saving change cannot turn the two round.
            jobBegan: shortId => shortId.Length > 0 && shortId.All(char.IsAsciiLetterOrDigit)
                && Path.Combine(ClaudeConfigHome, "jobs", shortId) is var folder && Directory.Exists(folder)
                    ? Maybe.From(new DateTimeOffset(Directory.GetCreationTimeUtc(folder)))
                    : Maybe<DateTimeOffset>.None,
            // And says on each running row whether words still wait in that session's inbox or mid-turn file here (Deskbar
            // task e27d08ab), so the client turns the comments its waiter took from "sent" to "read". File looks only, safe
            // on the pool where the rows are put together.
            unread: commentInbox.Waiting,
            // And approves the moves from the client's Claude accounts, carried on each start, to this PC's (Deskbar task
            // db1f200c), so a session started as an account this PC never signed in to does not stop on the account picker.
            approveMoves: claudeAccounts.ApproveCarried,
            // And reports this PC's logins to the client with its rows (Deskbar task ca4f20b4), so a session started here
            // carries on when it moves back to the client or on to another server.
            logins: claudeAccounts.Logins,
            // And records in this PC's wake ledger the Stop nudges the client answers its hosted sessions' turn ends with
            // (report Deskbar-reports #166), since their transcripts, which the usage digest reads, are on this PC.
            recordWake: wakes!.Record,
            // And compacts a big session that was moved here cold before its resume (Deskbar task 7fa337d4), on the UI
            // thread where ClaudeSessions lives.
            compactMoved: (taskId, sessionId, folder) =>
                Dispatcher.InvokeAsync(() => claudeSessions.CompactMoved(taskId, sessionId, folder)).Task.Unwrap());
        // And relays a hosted session's permission questions to the client's task page, applying the clicks that come back.
        hostedQuestionRelay = new Deskbar.Hosting.HostedQuestionRelay(PermissionDesk, remoteLink!, remoteHosting.TaskOfSession,
            manager.StateChanged.StartWith(System.Reactive.Unit.Default).Select(_ => manager.State.ClaudePermissionsInEffect),
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            ClickTrace.Write);
        // And sends the starts of repos set to run there (`remote run-on`) to the paired server, joining what it runs.
        // Pickup leaves a task alone while its start is on the way to the server (report Deskbar-reports#78, fault 1).
        claudeSessions.WaitsForServer = taskId => hostedStarts?.Waits(taskId) ?? false;
        // And a start under way to a server is "starting" like one here (Deskbar task 0ea9c4b1): the Inbox puts the task
        // on top the moment it is added and started, not when its session joins from the server's rows.
        claudeSessions.StartsOnServer = taskId => hostedStarts?.Starts(taskId) ?? false;
        // And picks up only a task whose start would go somewhere now, never one that would wait for a server (server-first
        // placement PR 3): pickup's starts go now or not at all.
        claudeSessions.PlaceFor = (task, folder) => hostedStarts?.PlaceFor(task, folder) ?? new Core.Remote.Placed.Here();
        // The parts below that send a message a task picture can be named in (a start, a call's answer, the task record, a
        // comment) send through this: it carries the pictures the message names to the server before the message
        // (PictureCarryingLink, remote sessions design "Pictures"), so a session there can read them.
        picturesLink = new Core.Remote.PictureCarryingLink(remoteLink!, AppPaths.NewStateDir, ClickTrace.Write);
        hostedStarts = new Remote.HostedStarts(manager, tasks!, picturesLink, new Deskbar.Windows.Claude.GitCli(), claudeSessions.PlacementLoad,
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            ClickTrace.Write,
            // Kept across a restart beside waiting-starts.json (review finding 2): the starts that waited for a server are
            // asked for again through Start, his clicks as clicks, and the sends not answered yet hold their tasks again.
            savedFile: Path.Combine(AppPaths.NewStateDir, Core.Remote.HostedStartsSaved.FileName),
            restart: (task, folder, clicked) => claudeSessions?.RestartSaved(task, folder, clicked),
            hereAgain: (task, folder, clicked) => claudeSessions?.StartSavedHere(task, folder, clicked)
                ?? System.Threading.Tasks.Task.FromResult(CSharpFunctionalExtensions.Result.Failure<string>("Claude sessions are not running")),
            // The restored waiting starts wait for this PC's first list read to settle and for the servers' reports, so
            // they are not all placed here at once on every restart (second review, finding 1).
            settled: () => claudeSessions?.SettledForStarts() ?? false,
            // A fresh start from a main checkout first checks the task's earlier sessions' work folders (task 12bb31f2).
            transcriptOf: session => claudeSessions?.TranscriptOf(session) ?? CSharpFunctionalExtensions.Maybe<string>.None,
            // And a comment the server's waiter took turns read only when no session of this PC still holds words for the
            // task in its inbox here (Deskbar task e27d08ab, HostedStarts.ReadOnServer).
            waitsHere: commentInbox.Waiting,
            // Before an auto start of an unpinned task leaves this PC, one cheap call asks whether the task needs this PC
            // (Core.Remote.PlacementCheck, Deskbar task baf4e710); "this PC" pins it here and starts it here.
            checkPlace: task => claudeSessions?.CheckPlace(task, remoteLink!.Servers)
                ?? System.Threading.Tasks.Task.FromResult(CSharpFunctionalExtensions.Maybe<Core.Remote.PlacementNeed>.None),
            // Every start and move carries this PC's Claude logins (uuids only), so the server approves the session's account
            // before it runs there (Deskbar task db1f200c, StartHosted.Logins).
            logins: claudeAccounts.Logins,
            // And keeps and approves the logins each server reports with its rows (Deskbar task ca4f20b4, HostedRows.Logins),
            // so a session started on a server carries on when it moves here or on to another server.
            serverLogins: claudeAccounts.ApproveCarried);
        // And runs what those sessions report (their hooks and task commands, carried here by the server) against their
        // tasks, through the same gate and handlers as the pipe (remote sessions step 4).
        hostedCalls = new Remote.HostedCallRunner(tasks!, picturesLink, hostedStarts, RunControl, Path.Combine(AppPaths.NewStateDir, "remote"),
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            ClickTrace.Write);
        // And sends them this PC's comments, Stop and End (remote sessions step 5, part A), queued while the server is away.
        hostedActs = new Remote.HostedActSender(tasks!, picturesLink, hostedStarts, Path.Combine(AppPaths.NewStateDir, "remote"),
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            ClickTrace.Write, wakes!.Record);
        // The SSH window on a hosted session, pushed off by the server's hidden attach when a Stop or a ticked comment goes
        // through it, opens again once the server answers (Deskbar task c5e26d86, HostedActSender.ReopenWindow). The task
        // actions are built further down, so both are read at the call.
        hostedActs.WindowOpen = taskId => tasks!.Board.Tasks.TryFirst(t => t.Id == taskId).Map(t => ClaudeTaskActions.HasWindow(manager, t)).GetValueOrDefault(false);
        hostedActs.ReopenWindow = (taskId, sessionId) => claudeActions?.ReopenHosted(taskId, sessionId);
        // End on a hosted session crosses the link too.
        claudeSessions.EndHosted = hostedActs.End;
        // And keep-warm, judged here from the facts the server sends, its rounds carried out there (part B, "this PC decides").
        claudeSessions.HostedWarmthOf = session => session.Host.HasValue && hostedStarts is { } known
            ? known.WarmthOf(session.Host.Value, session.Id) : Maybe<Core.Remote.HostedWarmth>.None;
        claudeSessions.CanAskHosted = hostedActs.CanAsk;
        // And the busy pause, by the server's own load (part B, "busy pause decided on the server").
        claudeSessions.HostedLoadOf = server => hostedStarts?.LoadOf(server) ?? Maybe<(Maybe<DateTimeOffset>, string, bool)>.None;
        claudeSessions.HostedBusy = sessionId => hostedStarts?.Busy(sessionId) ?? false;
        // And what `task health` says of such a session and of the starts a server refused (Deskbar-reports #37).
        claudeSessions.HostedHealthOf = session => hostedStarts?.HealthOf(session) ?? Maybe<Core.Tasks.HostedHealth>.None;
        claudeSessions.RefusedStartsOf = taskId => hostedStarts?.RefusedOf(taskId) ?? [];
        claudeSessions.AskHosted = (taskId, session, kind, text, within) => hostedActs.Ask(taskId, session, kind, text, within);
        // And keeps a copy of those sessions' transcripts here (remote sessions step 6), so their pages show their steps,
        // their Terminal tab draws and their cost counts. Local, not roaming: transcripts are big (HostedTranscripts).
        hostedTranscripts = new Remote.HostedTranscripts(tasks!, remoteLink!, Path.Combine(AppPaths.LocalRoot, "remote"),
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            ClickTrace.Write);
        claudeSessions.HostedTranscript = hostedTranscripts.PathOf;
        // And moves a task's session to another machine with its conversation ("Restart on", `task restart --on`; server-first
        // placement PR 3b). Whether Claude is in a turn on it is read from the task actions, built further down.
        sessionMover = new Remote.SessionMover(tasks!, remoteLink!, new Deskbar.Windows.Claude.GitCli(), hostedStarts, hostedTranscripts, claudeSessions,
            (taskId, session, kind, text, within) => hostedActs.Ask(taskId, session, kind, text, within),
            (task, session) => claudeActions?.InTurn(task, session) ?? true,
            () => manager.State.ReposFolder, () => manager.State.ClaudeTaskModelInEffect, claudeHome, Path.Combine(AppPaths.NewStateDir, "remote"),
            ClickTrace.Write,
            // For a session that moves itself once its turn ends (`task restart --after-turn`, Deskbar task baf4e710).
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            // Right before a session moved here resumes, the moves from the servers' accounts to this PC's are approved
            // again (Deskbar task ca4f20b4): a running session here may have saved an older .claude.json over them.
            approveAccounts: () => claudeAccounts.ApproveCarried([]));
        // The busy hold leaves a task alone while its session moves (Deskbar task 06a12c6c).
        claudeSessions.MovingTask = sessionMover.Moving;
        // A comment for a session whose PC has been out of reach a few minutes continues it here (Deskbar task b7135fd2).
        hostedActs.ContinueHere = sessionMover.ContinueHere;
        // And runs a question's command on the server its session runs on (the Run button, PR 3b).
        remoteRuns = new Remote.RemoteRunSender(tasks!, remoteLink!,
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            ClickTrace.Write);
        // And shows the questions those sessions ask as cards on their tasks' pages (copies of the server's), sending the
        // clicks back. RemoteControl decides which copies a card would show.
        hostedQuestionMirror = new Remote.HostedQuestionMirror(PermissionDesk, tasks!, remoteLink!, control.HostedQuestions,
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            ClickTrace.Write);
        if (tasksBoard is not null) tasksBoard.HostedQuestions = hostedQuestionMirror;
        // What this PC runs for the paired client, on its own bar and tasks panel (task ee0bf0c4): read at each paint, and
        // repainted whenever RemoteHosting publishes a new view (a record, a mirrored task, a memory sample, the link). The
        // panel is refreshed only while it shows; it builds its view afresh when it opens.
        if (tasksBoard is not null) tasksBoard.HostedSessions = () => remoteHosting?.View ?? Core.Remote.HostedView.Empty;
        remoteHosting.Shown
            .ObserveOn(new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)))
            .Subscribe(_ =>
            {
                floatingBar?.RepaintHosted();
                // Coalesced with the board's other background pulses (TasksBoard.Coalesce.cs).
                if (tasksBoard is { IsOpen: true } board) board.RefreshSoon();
            });

        // Petre's comment on a task reaches its Claude session, waking it if idle (CommentWaker; plan
        // docs/superpowers/plans/2026-11-24-comment-wakes-session.md). It reads the sessions' list ClaudeSessions keeps,
        // and resumes or stops through it, so its resumes share the keeper's guards against starting a copy.
        // Questions whose pull requests have merged settle themselves (PullRequestWatch): `gh` runs on the thread pool,
        // the board is read and changed on this thread through the same dispatcher scheduler.
        pullRequestWatch = new Core.Tasks.PullRequestWatch(tasks!, Deskbar.Windows.Claude.GitHubCli.PullRequest,
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            trace: ClickTrace.On ? ClickTrace.Write : null);

        // A Done task's change shows a hollow ring until it runs (task 8470d176, RunningChanges): for a pull request of
        // this app's own repository (the one UpdateService reads releases from), the watch asks GitHub whether the commit
        // this Deskbar was built from contains its merge; for one of any other repository it asks only whether it merged,
        // and the ring fills when a session reports the deploy (`task deployed`) or "Mark deployed" is picked. A build
        // whose version carries no commit (none should, but a hand-made one might) gets no watch, and every Done task
        // keeps the full tick.
        runningChangeWatch = Core.Tasks.RunningBuild.Of(Core.Tasks.RunningBuild.DeskbarOwner, Core.Tasks.RunningBuild.DeskbarRepo, UpdateService.RunningVersion)
            .Map(build => new Core.Tasks.RunningChangeWatch(tasks!, build, Deskbar.Windows.Claude.GitHubCli.Arrival,
                new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
                trace: ClickTrace.On ? ClickTrace.Write : null,
                // Task 4d890f8c: whether the user may merge in each repository, once per repository per run (MergePermissions).
                canPush: Deskbar.Windows.Claude.GitHubCli.CanPush))
            .GetValueOrDefault();
        if (runningChangeWatch is null && ClickTrace.On)
            ClickTrace.Write($"running changes: no watch, the version {UpdateService.RunningVersion} names no commit");

        // DESKBAR CHECKS A DEPLOY ITSELF (Deskbar task 30a1e404, spec docs/superpowers/specs/2026-11-29-deploy-recipes-design.md):
        // a session that knows the page its app reports its commit on hands the check over (`task deploy-check`) and stops,
        // and this watch reads the page every 5 minutes and asks GitHub's compare (the same GitHubCli.Arrival the watch
        // above uses) whether that commit holds the task's merge, waking no session. Built always, like the watches around
        // it: with no live recipe on the board it reads nothing. One HttpClient for the process (no cookies, 10 second
        // timeout, "Deskbar/<version>" as UpdateService sends it).
        var deployPageClient = Core.Tasks.DeployPages.NewClient(UpdateService.RunningVersion);
        deployRecipeWatch = new Core.Tasks.DeployRecipeWatch(tasks!, url => Core.Tasks.DeployPages.ReadAsync(deployPageClient, url),
            Deskbar.Windows.Claude.GitHubCli.Arrival,
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            trace: ClickTrace.On ? ClickTrace.Write : null,
            // A recipe's named commits (`--commit`, Deskbar-reports #144) are compared with the page's commit here.
            holds: Deskbar.Windows.Claude.GitHubCli.Holds);

        // DESKBAR WATCHES THE PULL REQUESTS (task c8e6967d, spec docs/superpowers/specs/2026-11-27-repo-watcher-design.md):
        // once a minute it asks GitHub about every repository with a task in flight and nudges the sessions through
        // CommentWaker (below). Like the other watches it is built always and asks nothing while no task is in flight; the
        // `enabled` check keeps it silent while sessions do not keep their tasks (ClaudeTasksInEffect), as CommentWaker's.
        repoWatchPoll = new Core.Tasks.RepoWatchPoll(tasks!, Deskbar.Windows.Claude.GitHubCli.Repository, Deskbar.Windows.Claude.GitHubCli.Runs,
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            trace: ClickTrace.On ? ClickTrace.Write : null,
            enabled: () => manager.State.ClaudeTasksInEffect,
            // A run a newer merge cancelled is followed to the run that took over (Deskbar task 08bafb3c).
            lookLater: Deskbar.Windows.Claude.GitHubCli.LaterRuns,
            // A merge into another feature branch waits for the pull request that takes that branch on (Deskbar-reports #179).
            lookTakers: Deskbar.Windows.Claude.GitHubCli.Takers);

        // CI NEWS (Deskbar task 4c8b43d7): GitHub's organisation webhook posts every finished run to the relay at
        // report.deskbar.app, which passes a summary to every connected Deskbar whose GitHub user belongs to that
        // organisation. A run finishing in a repository the watch cares about makes it look within seconds instead of at
        // the next minute (RepoWatchPoll.Heard). The token is gh's own (gh auth token), sent only while sessions keep
        // their tasks; with no gh, a refused token or the relay down, the minute poll above runs alone as before.
        ciNews = new Core.Tasks.CiNewsClient(Deskbar.Windows.Claude.GitHubCli.Token, () => manager.State.ClaudeTasksInEffect,
            $"Deskbar/{Core.Reporting.ReportVersion.Of(UpdateService.RunningVersion)}",
            trace: ClickTrace.On ? ClickTrace.Write : null);
        ciNewsHeard = ciNews.News
            .ObserveOn(new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)))
            .Subscribe(news => repoWatchPoll?.Heard(news));
        ciNews.Start();

        // The issue watch (Deskbar task 4c1efc97, and the PR comment watch): once a minute it asks each repository with a
        // watched issue or pull request what changed (GitHubCli.Changed), looks only at those threads (GitHubCli.Issue),
        // writes the other side's new comments onto the task and wakes its session through the same WatchNudges
        // CommentWaker delivers (below). With no watched thread on any open task it runs no gh at all.
        issueWatchPoll = new Core.Tasks.IssueWatchPoll(tasks!, Deskbar.Windows.Claude.GitHubCli.Issue,
            Deskbar.Windows.Claude.GitHubCli.Changed, Deskbar.Windows.Claude.GitHubCli.Login,
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            trace: ClickTrace.On ? ClickTrace.Write : null,
            enabled: () => manager.State.ClaudeTasksInEffect,
            // This PC's own claims are no news to a click-made task waiting for Start (TaskIssues.Step, re-review R4).
            machineId: manager.MachineId(),
            // A closed task's picked-up thread belongs to the main PC's inbox when that is another PC (Deskbar task b33b9d9f).
            anotherPcIsMain: () => manager.State.MainPcId is { } main && main != manager.MachineId());

        // The Claude inbox (PR comment watch part 2, App.Inbox.cs): once a minute it asks GitHub for the threads assigned to
        // this gh login with the label `claude` and for the team intake's unassigned ones, claims each it takes, makes its
        // task and starts a capped session where this PC has a clone. Silent while ClaudeTasksInEffect is off, as above.
        StartClaudeInbox(manager, tasks!,
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)));
        // The people on tasks get their GitHub profile names (Deskbar task 6808d744, TaskPeopleNamer): the issue watch and
        // the filing hook add people by login, and the inbox line shows them by name. The same cache as the inbox's takes.
        peopleNamer = new Core.Tasks.TaskPeopleNamer(tasks!, personNames,
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            ClickTrace.On ? ClickTrace.Write : null);
        // The main PC (App.MainPc.cs, Deskbar task 8875a256): which PC of this gh login takes labelled threads, read from the
        // login's gist once a minute. The inbox above runs only on that PC (AppState.ClaudeInboxInEffect).
        StartMainPcWatch(manager,
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)));

        // The task issue's writer (App.TaskIssues.cs, spec 2026-12-10-task-issue-design.md): once a minute it opens the own
        // GitHub issue of a task in a switched-on repository (one a minute), keeps its title and body current and closes or
        // reopens it with the task. Silent while ClaudeTasksInEffect is off, and without gh it calls nothing else.
        StartTaskIssues(manager, tasks!,
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)));
        // A task's own workspace's close (App.OwnWorkspaces.cs, Deskbar task 683b662c): its windows back to the task's
        // workspace and the throwaway deleted when the task closes.
        StartOwnWorkspaces(manager, tasks!,
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)));
        // The "Start a Deskbar task" button's task maker (App.TaskIssues.cs, control command `task new-from`).
        StartTaskFromThread(manager, tasks!);
        // The button atop a recorded pull request's description (App.TaskIssues.cs, PullRequestButtons).
        StartPullRequestButtons(
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)));

        commentWaker = new CommentWaker(tasks!, () => manager.State.ClaudeTasksInEffect, claudeSessions.Live, claudeSessions.Resumable, claudeSessions.EndedOnApiError, commentInbox,
            claudeSessions.ResumeWith, claudeSessions.StopForResume, ClickTrace.On ? ClickTrace.Write : null,
            // A comment on a recurring task between runs starts a run (WakePlan.FreshRun, task 0b78269e). The runner is
            // built just below, after the Claude actions; this is read when a comment arrives.
            // Petre's own comment starts that run uncapped, like his other comments (usage pacing step 3, section 4).
            startRun: (id, byUser) => recurringRunner?.RunNow(id, byUser) ?? Result.Failure("Deskbar is still starting up"),
            // A comment that opens with a skill Claude Code lists where one of the task's sessions works is delivered with
            // the request to run it (task 29bdd158). Any skill there, the user's and the plugins' as well as the repo's
            // (Deskbar-reports #22, task 48275e6a, SkillCatalog.Runs): until then only the comment box's own list counted,
            // the repo's skills, and "/humanizer" in a comment went as plain words. Probes a folder not asked yet.
            knowsSkill: (task, skill) => skillCatalog.Runs(SessionRepos(task), skill, name => SkillFileOf(task, name).HasValue),
            // ...and one whose file says Claude Code runs it only when typed goes as the session's typed prompt instead
            // (Deskbar-reports #13, ClaudeSkills.UserOnly), since the Skill tool refuses such a skill.
            userOnlySkill: UserOnlySkillOf,
            // ...and a session in a terminal or VS Code window, which no resume reaches, follows that skill's file itself,
            // since the user typed the command (Deskbar-reports #22, SessionBriefing.Commented's skillFile).
            skillFileOf: SkillFileOf,
            // A5 of the limit-resume fix: a message Deskbar wrote for a session held by the usage limit waits in its inbox.
            heldByLimit: claudeSessions.HeldByLimit,
            // C3 and usage pacing step 3: with no free slot under the pace, a message Deskbar wrote that would start a turn
            // waits in the waker until one frees, instead of in an inbox a live waiter would read at once.
            freeSlots: claudeSessions.FreeSlotsForMessages,
            // Task ce120532: a rebase nudge skips a full pace but not a pace of 0 (CommentWaker.SkipsPace).
            paceStopped: claudeSessions.StopsAutomaticWork,
            // Deskbar task 861bbb5a: a priority task's messages skip the pace and the reserve, up to the last 5%.
            priorityRuns: claudeSessions.PriorityRuns,
            woke: claudeSessions.NoteWoken,
            // An @browser comment does not restart a session Deskbar last resumed with --chrome (task 3c321bab).
            runsWithChrome: claudeSessions.RunsWithChrome,
            // Task 9368d342: a big background session gone cold is stopped and resumed with the message, which compacts it
            // first, rather than handed the message by its waiter, which would reload the whole conversation uncached.
            compactFirst: claudeSessions.CompactsFirst,
            // Every message handed to a session, with why it was sent, in the wake ledger (WakeLog above).
            recordWake: wakes!.Record,
            // Task baf83d68: Deskbar's own messages for a task Petre held by hand (`task hold`) wait until he starts it again.
            heldByYou: claudeSessions.HeldByYou,
            // ...and his own comment, or the manager's relay of it, ends that hold as it goes.
            endHold: claudeSessions.EndHold,
            // Task 42d9a932: comments waiting their turn are kept in comment-queue.json beside state.json (so DESKBAR_APPDATA
            // moves it too), and the ones a restart cut off are queued again at this start.
            pending: new Core.Tasks.PendingComments(Path.Combine(AppPaths.NewStateDir, Core.Tasks.PendingComments.FileName),
                ClickTrace.On ? ClickTrace.Write : null),
            // Task 2d78c194: Deskbar's own watch nudges waiting their turn (a followed merge's "runs finished" held for a slot,
            // say) are kept in watch-nudges.json beside it, so the self-update that merge's release brings does not lose them.
            pendingNudges: new Core.Tasks.PendingNudges(Path.Combine(AppPaths.NewStateDir, Core.Tasks.PendingNudges.FileName),
                ClickTrace.On ? ClickTrace.Write : null),
            // Deskbar task b3da6664 ("commenting should wake it up"): the user's comment on a task none of whose sessions can
            // be resumed starts a new session there (WakePlan.StartNew). The Claude actions are built just below; this is
            // read when a comment arrives. PR comment watch (whole-branch review, Important 2): a colleague's reply on
            // GitHub (a watch nudge that may start one, byUser false) starts the session CAPPED through StartForReply, so
            // a hold or a session already on the task stops it and the wake ledger does not record it as his click.
            // A reply's start that fails after it was accepted calls failedLater (Deskbar task 1a2af3a6): CommentWaker then
            // hands a task the other side finished to its user. His comment's start keeps its failure line alone.
            startNew: (task, byUser, failedLater) => (byUser ? claudeActions?.StartForComment(task) : claudeActions?.StartForReply(task, failedLater))
                ?? Result.Failure("Deskbar is still starting up"),
            // A comment posted with "Stop Claude's turn and send now" ticked (task 060f6502) stops the turn this way: the
            // stopped turn is recorded and an attached window reopens, as after the Stop button.
            stopForComment: claudeSessions.StopForComment,
            // Deskbar task 6dd2fd82: his comment stops a background session waiting on a dialog nobody can answer, but not
            // while the desk still holds its card (he can answer it on the page) or one was answered moments ago.
            cardHeld: PermissionDesk.Asks,
            answeredOnCardSince: PermissionDesk.AnsweredOnCardSince,
            // Deskbar task 3fa342e8: a comment he posted with No to the reserve question waits while usage is inside the
            // reserve, and goes once it is not (the same reserve the question asked about, ReserveAsk). Passed here, not in
            // the initializer, because a restart's replay of a held comment runs inside the constructor.
            inReserve: () => claudeSessions.InReserve().HasValue,
            // Deskbar task 7b445bda (Petre's "A: hold cold wakes past 85%"): past the reserve setting's own line, a message
            // of Deskbar's that would wake a session gone cold waits for the reset, however far the shrinking reserve has
            // moved the pace's line.
            coldWakeHeld: claudeSessions.ColdWakeHeld,
            // Deskbar task a70d8864: what holds Deskbar's messages now, so a wake the usage holds is filed under Usage
            // limit, not under "Waiting for a slot" (CommentWaker.ReportHeld, TaskService.WakeHeldByUsage).
            messagesHeldByUsage: claudeSessions.MessagesHeldByUsage,
            // Task e139c2a4: a ticked comment or a "Stop and send" press first presses Esc and types, keeping the session.
            escapeForComment: claudeSessions.EscapeForComment,
            // Deskbar task 7e9980b9: after an account switch the tasks the old account's reserve stopped carry on past a full
            // pace, up to claude-max-sessions.
            carriesPastPace: claudeSessions.CarriesPastPace)
        {
            // Deskbar-reports #32: while a session of the task waits on a question at its start (the project's MCP servers to
            // approve, say), a comment starts and resumes nothing there and the thread says so once (WakePlan.WaitsAtStart).
            Unbegun = claudeSessions.Unbegun,
            // Deskbar task 2d7d202f: while a session started for the task moments ago is not listed yet, a comment starts and
            // resumes nothing beside it and the thread says so once (WakePlan.NotListedYet, LateListing's header).
            Unlisted = claudeSessions.Unlisted,
            // Remote sessions step 5, part A: a comment for a session the paired server runs crosses the link (WakePlan.Server)
            // instead of the old "comments do not reach it there yet".
            ToServerTakes = session => hostedActs?.Takes(session) ?? false,
            // Deskbar task 45474ac2: a hosted session its server's rows still call running takes the comment there, even when
            // this PC has marked its entry ended (the Stop button's stop and resume), instead of a new start the server ignores.
            ServerRuns = (taskId, session) => session.Host.HasValue && (hostedStarts?.Runs(taskId, session.Id, session.Host.Value) ?? false),
            // While a task's session moves to another machine ("Restart on", PR 3b), its messages wait for the move's end.
            Moving = taskId => sessionMover?.Moving(taskId) ?? false,
            ToServer = (taskId, session, message, comments, reason, turnAge, intoTurnOnly, stopsTurn) =>
                hostedActs?.Comment(taskId, session, message, comments, reason, turnAge, intoTurnOnly, stopsTurn),
            ToServerInTurn = sessionId => hostedStarts?.Busy(sessionId) ?? false,
            // Deskbar task 02a17107: Deskbar's own message handed to an idle session's live waiter is watched until its
            // turn starts, and the task says what the screen waits on when none does (ClaudeSessions.Landing.cs).
            HandedOver = (taskId, sessionId, since) => claudeSessions.ExpectTurn(taskId, sessionId, since, LandingRoad.Handover),
        };
        // Deskbar task b34d2279: a task whose wake waits for one of this PC's slots moves to a server with room
        // (SessionMover.DueBusyMoves, ClaudeSessions.WaitingForSlot), judged by what the queue holds for a slot right now.
        claudeSessions.HeldForSlot = taskId => commentWaker?.HeldForSlot(taskId) ?? false;
        // The same for a message a paired server delivered to a hosted session: the hooks reach this PC, the screen is read
        // there (HostedActKind.Screen), and the rows say whether the session is stuck.
        if (hostedActs is { } actsForLanding && hostedStarts is { } startsForLanding)
        {
            actsForLanding.Landing = claudeSessions.ExpectTurn;
            claudeSessions.HostedLandingCheck = new HostedLanding(startsForLanding.Stuck, startsForLanding.MachineOf, actsForLanding.ReadScreen)
            {
                // Deskbar task a1580e20: a server that sends the screen's text lets its dialog be asked on the task, and its
                // rows say which sessions wait on one, for the waiting watch.
                SendsScreen = actsForLanding.PressesScreen,
                ScreenText = actsForLanding.ScreenText,
                WaitsOnDialog = startsForLanding.WaitsOnDialog,
            };
        }
        // The bar's "4 wait" counts the deliveries the waker holds for a slot (usage pacing step 3).
        // Deskbar task e0324eb0: a session waiting at its start on the project's MCP servers asks about them on its task, and
        // the task's buttons answer it without a terminal (McpQuestions). Asked where each road learns of such a session: a
        // start here, a message that found it waiting, a paired server's row.
        mcpQuestions = new McpQuestions(tasks!, claudeSessions, () => hostedActs, MachineOf, ClickTrace.Write);
        claudeSessions.StartWaits = mcpQuestions.AskHere;
        commentWaker.StartWaits = mcpQuestions.AskHere;
        if (hostedStarts is { } startsOnServers)
        {
            startsOnServers.StartWaits = mcpQuestions.AskOn;
            startsOnServers.StartGoes = mcpQuestions.NoLongerWaits;
            // A task whose hosted session stopped on the usage limit starts again by itself once it lifts (Deskbar task
            // 9c6fceac, HostedLimitResume): the limit is read from the session's mirrored transcript, the lift from any
            // live session on the same server that the API answered since, and the start is a fresh capped one in the
            // task's folder, as a colleague's reply starts one (not Petre's click).
            startsOnServers.LimitOf = claudeSessions.HostedLimitOf;
            startsOnServers.AnsweredOn = (server, since) => tasks!.Board.Tasks
                .SelectMany(t => t.Sessions)
                .Where(s => s.IsLive && s.Host.HasValue && s.Host.Value == server)
                .Any(s => claudeSessions.HostedAnsweredSince(s, since));
            startsOnServers.StartAfterLimit = (task, failedLater) => claudeActions is { } actions
                ? actions.StartForReply(task, failedLater)
                : Result.Failure(ClaudeActionsNotReady);
        }
        // A server's refusal of the answer lets the question be asked again at once.
        if (hostedActs is { } actsToServers) actsToServers.StartAnswered = mcpQuestions.Carried;
        // Deskbar task bf518019: a dialog only the screen shows (the account picker after a login switch, any picker no hook
        // hears) is asked on its task with its answers as buttons, and a click presses the answer in the session through a
        // hidden attach (ScreenQuestions). Asked when a message started no turn, and when a background session has waited
        // on a dialog that no permission card of Deskbar's explains.
        screenQuestions = new ScreenQuestions(tasks!,
            new ScreenPresser(claudeSessions.ReadScreenText, (shortId, folder) => Deskbar.Windows.Claude.ClaudeAttach.Open(shortId, folder)),
            task => ClaudeTaskActions.HasWindow(manager, task), ClickTrace.Write,
            // Deskbar task e326bbe7: a click with a Deskbar window open on the session is pressed, and that window, which the
            // hidden attach pushed off, is opened again.
            claudeSessions.ReopenWindowOf);
        // Deskbar task a1580e20: the same for a session a paired server hosts; the server reads its screen and presses the
        // answer there (HostedActSender.ScreenSeat, the ScreenPress act). Only for a server that does both.
        claudeSessions.HostedScreenAsk = (taskId, session, dialog) =>
            hostedActs is { } acts && acts.PressesScreen(session) && screenQuestions?.AskOn(taskId, session.Id, acts.ScreenSeat(taskId, session), dialog) == true;
        claudeSessions.ScreenAsk = screenQuestions.Ask;
        claudeSessions.ScreenAsking = screenQuestions.Asking;
        claudeSessions.PromptCarded = PermissionDesk.Asks;
        screenQuestions.NotAnswered = claudeSessions.LookAgain;
        claudeSessions.HeldDeliveries = () => commentWaker?.HeldCount ?? 0;
        // The usage log (task 3206e543): what ClaudeSessions decides, and the messages the waker holds for a slot.
        claudeSessions.UsageLog = usageLog;
        commentWaker.UsageLog = usageLog;
        permissionKeeper = new Core.Tasks.PermissionKeeper(PermissionDesk,
            // A profile with no panel state yet is on the Inbox, the default since task 43a11881 (AppState.TasksInbox).
            manager.StateChanged.Select(_ => manager.State.ClaudePermissionsInEffect
                && manager.State.TasksInbox),
            claudeSessions.Live, new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            () => DateTimeOffset.UtcNow);

        // ...and what a click on a task does with those sessions (ClaudeTaskActions, Task 9): the double-click's session
        // window, "Start Claude on this", the thread's list and Open, the pipe's three verbs. Its answers land on this
        // thread through the same dispatcher scheduler. The windows it brings forward are brought the way a click on an
        // icon brings one (WorkspaceManager.JumpTo); the terminals it opens are started through ProgramStarter, like
        // `deskbar.cmd start`, and expected on the task's workspace (StartIn).
        var claudeActivator = new WindowActivator();
        // A task titled with a skill runs it only where Claude Code listed it (task 3a872301, review finding 1).
        claudeSessions.KnowsSkill = (folder, skill) =>
            skillCatalog.Kept(Deskbar.Core.Tasks.ClaudeStart.RepoOf(folder)).Map(skills => skills.Contains(skill)).GetValueOrDefault(false);
        // A start that waited when Deskbar closed goes back in the queue in its task's one folder (task baf83d68, item 8,
        // ClaudeSessions.RequeueStart). Read through the field, since claudeActions is made just below.
        claudeSessions.FoldersOf = task => claudeActions?.Folders(task) ?? [];
        // Claude's backlog tasks nobody started get a session by themselves when a slot is free (task 54139aa1,
        // ClaudeSessions.Pickup.cs); off in the tests' ClaudeSessions, on in the app.
        claudeSessions.PickUpTasks = true;
        claudeActions = new ClaudeTaskActions(tasks!, manager, claudeSessions.Live, new ClaudeTaskSeams(
                // Every start waits for a free slot under the cap on running task sessions (C3 of the limit-resume
                // fix), except the user's own click below.
                Start: (task, folder, model) => claudeSessions.Start(task, folder, model),
                Resume: claudeSessions.ResumeNow,
                Launch: ProgramStarter.Start,
                EditorWindow: SessionWindowOf,
                BringForward: window => manager.JumpTo(window, claudeActivator),
                // "Expired" (the spec, "Ended sessions and transcript retention"): Claude Code deleted the transcript.
                // ClaudeSessions looks for it the way the keeper does, worktree project folders included, so the
                // thread and the keeper cannot disagree about whether a session can be resumed. A session whose folder is
                // gone counts as expired too (ClaudeSessions.Resumable, task 0bdf74d0), so its thread offers Start.
                TranscriptExists: claudeSessions.Resumable,
                // The folders the VS Code windows on a workspace show (the one in front for a free task), by name, as
                // their titles carry them (EditorFolder.Of); ClaudeStart.EditorRepos makes them full paths.
                EditorFolderNames: workspace => EditorFolderNamesOn(workspace.Or(manager.CurrentWorkspaceId)))
            {
                // The user's own click starts at once, whatever the cap (C3 of the limit-resume fix).
                StartUncapped = (task, folder, model) => claudeSessions.Start(task, folder, model, capped: false),
                // Start's claim on a click-made task's thread (task issue spec, "The button" step 4): the Claude inbox's own
                // claim steps (App.Inbox.cs). Read when a Start presses it, long after start-up built the inbox.
                ClaimForStart = (id, thread) => claudeInbox?.ClaimForStart(id, thread)
                    ?? Task.FromResult<Core.Tasks.ClaimOutcome>(new Core.Tasks.ClaimOutcome.Failed("Deskbar is still starting up")),
                // The pipe's `task go` and `task open-session` wait for the usage pace (usage pacing step 3, section 4).
                ResumeHeld = claudeSessions.ResumeHeld,
                // A session Deskbar is taking a message to counts as working from the comment on (task 573d3323).
                TakingMessage = claudeSessions.TakingMessage,
                // A session on the paired server is working by the server's rows (Deskbar task 5602b339). Read late:
                // hostedStarts is built after this.
                HostedBusy = sessionId => hostedStarts?.Busy(sessionId) ?? false,
                TranscriptTurnOver = claudeSessions.TranscriptTurnOver,
                HostedCommentOnItsWay = sessionId => hostedActs?.CommentOnItsWay(sessionId) ?? false,
                HostedUnheard = session => hostedStarts?.Unheard(session) ?? false,
                // And the Stop button stops such a session's turn on the server (remote sessions step 5, part A).
                HostedStop = (taskId, session) => hostedActs?.Stop(taskId, session) ?? Result.Failure("Deskbar is still starting up"),
                // And Phone on such a session's line turns on Remote Control on the server (Deskbar task c1c2d155).
                HostedRemoteControl = (taskId, session) => hostedActs?.RemoteControlOn(taskId, session)
                    ?? Task.FromResult(Result.Failure<string>("Deskbar is still starting up")),
                // And the model menu on such a session's page (task 86347515).
                // The server's rows say what this PC's own list says for a session here: ended, or waiting on a question.
                HostedModelBlocked = session => hostedActs is not { } acts ? "Deskbar is still starting up"
                    : acts.ModelBlocked(session).TryGetValue(out var why) ? why
                    : session.Host.HasValue && hostedStarts?.EndedOn(session.Host.Value, session.Id) == true ? ClaudeTaskActions.ModelAsleep
                    : hostedStarts?.WaitsOnDialog(session) == true ? ClaudeTaskActions.ModeQuestionWaits
                    : Maybe<string>.None,
                HostedSwitchModel = (taskId, session, model) => hostedActs?.SwitchModel(taskId, session, model)
                    ?? Task.FromResult(Result.Failure("Deskbar is still starting up")),
                // Open Claude on a hosted session (remote sessions step 7): ssh to its server and `claude attach` there.
                HostedAttach = HostedAttachTarget,
                HostedSsh = HostedSshTarget,
                // A waiting session's subagents still out count it working (Deskbar task a4094a85).
                BackgroundOf = claudeSessions.BackgroundOf,
                TakingMessageChanged = claudeSessions.TakingMessageChanged,
                // And what Deskbar is doing to it meanwhile, for the chat's working line (Deskbar task 05ff383d).
                WakeStep = claudeSessions.WakeStepOf,
                // And a message the server just took for a hosted session counts it at work at once (Deskbar task ec5f971a).
                AwaitsTurn = claudeSessions.AwaitsTurn,
                // A start in flight hides the task window's Start button until its session is found (task ef2b68c9).
                Starting = claudeSessions.Starting,
                // Deskbar-reports #32: Open on a session waiting on a question at its start attaches a window to it, where the
                // question shows, rather than resuming it into the same question or calling it expired.
                Unbegun = claudeSessions.Unbegun,
                // An interactive session's console or terminal window, from its process up (task 0045ddbf,
                // SessionWindow.Of). Deskbar's own pid stops the walk: it may have started the console. The row's start
                // moment rules out a pid Windows reused after the list was read.
                SessionWindow = agent => agent.Pid.Bind(pid =>
                    Core.Tasks.SessionWindow.Of(new ProcessTree(), pid, agent.StartedAt, manager.KnownWindows, Environment.ProcessId)),
                Confirm =question => MessageBox.Show(question, "Deskbar", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes,
                // Inside the usage reserve his own start asks first (task 7b445bda, App.ReserveAsk.cs).
                GoPastReserve = GoPastReserve,
                PickFolder = PickClaudeFolder,
                // Several folders, or none: the pick window, with its ticks for what is offered (task 00a32cb6).
                AskFolder = FolderPickWindow.Ask,
                // A workspace's chosen folder is trusted in Claude Code's own file (task 50b61120).
                TrustFolder = folder => Deskbar.Hosting.ClaudeTrustFile.Accept(Deskbar.Hosting.ClaudeTrustFile.DefaultPath, folder),
                // The folder the workspace was given in the New workspace dialog (task 6edcc65a), read at each start so
                // a folder set a moment ago counts; the one in front for a free task, as for the editors above.
                WorkspaceFolder = workspace => workspace.Or(manager.CurrentWorkspaceId)
                    .Bind(id => manager.State.Workspaces.TryFirst(w => w.Id == id))
                    .Bind(w => Maybe.From(w.Folder)),
                // The folders "Don't offer this" hid on that same workspace (Deskbar task fe32c1a1).
                HiddenFolders = workspace => workspace.Or(manager.CurrentWorkspaceId)
                    .Bind(id => manager.State.Workspaces.TryFirst(w => w.Id == id))
                    .Map(w => (IReadOnlyCollection<string>)w.HiddenFolders)
                    .GetValueOrDefault([]),
                // The folders another group's workspace is home to (Deskbar task 1afff19c): a task filed here by mistake
                // and moved on leaves its repository out of this workspace's guesses. Read at each pick. Only the task's
                // OWN workspace, not the one in front: a free task's guesses come from free tasks, which no workspace's
                // home speaks for (review). The homes carry no git origin: ForeignFolders reads only the Folder's path,
                // so no git config is read on the UI thread for it (review).
                ForeignFolders = workspace => workspace
                    .Map(id => tasks is { } board
                        ? Core.Tasks.MisfiledTasks.ForeignFolders(board.Board, FolderHomes(manager.State.Workspaces), id)
                        : (IReadOnlyCollection<string>)[])
                    .GetValueOrDefault([]),
                // A task titled "/<skill>" starts in a folder that has the skill (task 3a872301).
                SkillsKept = skillCatalog.Kept,
                OfferTrustTerminal = message => MessageBox.Show(message, "Deskbar", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes,
                // Task 3641561d: a start that found no claude.exe offers to install Claude Code in a terminal.
                OfferInstall = message => MessageBox.Show(message, "Deskbar", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes,
                ClaudeInstalled = () => Deskbar.Windows.Claude.ClaudeLocator.Find().HasValue,
                // Task eb28fb28: Git and GitHub CLI are looked for too, so a clicked start can offer the setup window.
                MissingTools = Deskbar.Windows.Claude.ToolLocator.Missing,
                Tell = message => MessageBox.Show(message, "Deskbar", MessageBoxButton.OK, MessageBoxImage.Information),
                // An add box's task the usage reserve's No kept unstarted (task b120db86; since task 6ea4e6fb its start
                // waits in the queue until the usage allows): the tasks panel on it
                // (TasksBoard.ShowAddedTask). A start that goes opens nothing since task bb7c200c: the bar's "running ·
                // pending" chip lists it.
                ShowHeldTask = id => (tasksBoard?.ShowAddedTask(id) ?? Result.Failure("the tasks board is not ready"))
                    .TapError(e => ClickTrace.Write($"add box start: could not show task {id}: {e}")),
                // The add rows' open-in-window button (task 567c28f9): once its start has gone, the task's own window.
                OpenTaskWindow = id => (tasksBoard?.OpenWindow(id) ?? Result.Failure("the tasks board is not ready"))
                    .TapError(e => ClickTrace.Write($"add box start: could not open the window of task {id}: {e}")),
                // A double-click that brings back a task the keeper gave up on clears the give-up's resume count.
                Forget = claudeSessions.Forget,
                // "Stop Claude and close" (task 37cd7081): the same `claude stop` the comment wake uses.
                Stop = claudeSessions.StopNow,
                // End and End all sessions (Deskbar-reports #32): `claude stop`, the kill, the ended-by-you mark.
                EndSession = claudeSessions.EndSession,
                // The Stop button (task e58a63c4): `claude stop`, then the bare resume that brings the session back idle.
                StopTurn = claudeSessions.StopTurn,
                // The page's mode menu (task 423db406): a hidden `claude attach` that presses Shift+Tab (ModeSwitch).
                Attach = (shortId, folder) => Deskbar.Windows.Claude.ClaudeAttach.Open(shortId, folder),
                // Phone on a session's line (Deskbar task c1c2d155): a bridge its job's state.json names already.
                BridgeLink = shortId => Core.Tasks.SessionRemoteControl.BridgeLinkOf(Path.Combine(ClaudeConfigHome, "jobs"), shortId),
                // Start anyway and Hold (task baf83d68, ClaudeSessions.Hold.cs).
                StartAnyway = claudeSessions.StartAnyway,
                NewSessionStartedAnyway = claudeSessions.NewSessionStartedAnyway,
                // How many of CommentWaker's deliveries a Start anyway's reevaluate request waits behind (its reply says so).
                DeliveriesQueued = () => commentWaker?.Queued ?? 0,
                Hold = claudeSessions.Hold,
                // The session line's Compact and Clear (task 3cd6deba): stop if running, /compact, resume idle; and every
                // listed session of the task stopped before Clear starts a fresh one.
                Compact = claudeSessions.CompactSession,
                StopTaskSessions = claudeSessions.StopTaskSessions,
                // claude.exe's full path for the terminal windows, looked up at each launch like ClaudeCli's own calls
                // (task dbe25323); the bare name when it is nowhere, and wt then says so in its own window.
                Claude = () => Deskbar.Windows.Claude.ClaudeLocator.Find().GetValueOrDefault("claude"),
                // Windows Terminal when it is installed, else a console window of claude.exe's own (task abfe1db8: Windows
                // Server 2022 has no Windows Terminal). The console's title is kept by CLAUDE_CODE_DISABLE_TERMINAL_TITLE,
                // since it is how the window is found again.
                HasWindowsTerminal = Deskbar.Windows.Claude.ClaudeLocator.HasWindowsTerminal,
                OpenConsole = console => Deskbar.Windows.Processes.DetachedLauncher.StartConsole(
                    Deskbar.Core.Tasks.ClaudeStart.CommandLine(console), console.WorkingDirectory, console.Title.GetValueOrDefault(),
                    // A Git or gh put on the user's PATH while Deskbar runs reaches the console too (task eb28fb28).
                    console.Title.HasValue
                        ? new Dictionary<string, string> { [Deskbar.Core.Tasks.ClaudeStart.KeepTitleVariable] = "1", ["PATH"] = Deskbar.Windows.Claude.ToolLocator.FreshPath() }
                        : new Dictionary<string, string> { ["PATH"] = Deskbar.Windows.Claude.ToolLocator.FreshPath() }),
                // A command's Run button (Deskbar task 5b367f87): the PowerShell that drives the run and Git Bash, looked up
                // at each run and each hover, so a Git installed while Deskbar runs counts at once.
                RunTools = () => new Deskbar.Core.Tasks.RunTools(Deskbar.Windows.Claude.ToolLocator.PowerShell(), Deskbar.Windows.Claude.ToolLocator.GitBash()),
                // And for a session on a paired server, the command runs there (server-first placement PR 3b, RemoteRunSender).
                // Its output shows live in a mirror window here as it comes (Deskbar task 3cd9ec44).
                RunHosted = (taskId, session, run, mirror) => remoteRuns?.Run(taskId, session, run, mirror)
                    ?? CSharpFunctionalExtensions.Result.Failure<IObservable<string>>("The link to the other PC is not running, so the command cannot run there."),
                HostedServerName = session => remoteRuns?.NameOf(session) ?? "the PC this session runs on",
                DescribeHostedRun = (session, run) => remoteRuns?.Describe(session, run) ?? $"Run on the PC this session runs on, in {Core.Tasks.CommandRun.NameOf(run.Shell)}",
            },
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            trace: ClickTrace.On ? ClickTrace.Write : null);

        // ...and recurring tasks' runs (RecurringRunner; task 0b78269e, docs/superpowers/specs/2026-11-26-recurring-tasks-design.md),
        // started by the snooze sweep above and by a comment between runs (CommentWaker's startRun). A run is the quiet
        // start a session's `task subtask` uses (no window, no focus, no workspace switch) in the repeat's own folder and
        // model, with its failure handed back so the runner can ask its own question. Whether the last run still works is
        // the judgement the task's page shows ("Working"), with its transcript's last write for one that hangs (Deskbar
        // task 91dbb922), and nothing runs while Claude sessions do not keep their tasks.
        var actions = claudeActions;
        // A red main nobody could own gets a fix task of its own (Deskbar task adf1e10d, RepoWatch.RedMainFixTask.cs): the
        // task is made when the poll is applied, and its session starts here the quiet way `task subtask` starts one (no
        // window, no message box), in the repo of the task it was filed beside. A failed start lands in its thread
        // (SaidOnTask), and pickup can still start it later, since it is Claude's backlog task.
        tasks!.RedMainFixStarts.Subscribe(fix => actions.SaidOnTask(fix.Task.Id, actions.Start(fix.Task, fix.Folder, Maybe<string>.None, quiet: true)));
        // Task c4e6d782: a session whose conversation no longer fits ("Autocompact is thrashing") is replaced the way the
        // session line's Clear replaces one: its sessions stopped and a fresh one started on the task.
        claudeSessions.ClearForTurnError = (task, sessionId, failed) => actions.ClearSession(task, sessionId, failed: failed);
        recurringRunner = new RecurringRunner(tasks!, () => manager.State.ClaudeTasksInEffect,
            task => actions.RunPresenceOf(task, claudeSessions.LastSignOf, ClaudeTaskActions.HasWindow(manager, task)), claudeSessions.EndRun, Directory.Exists,
            // `clicked`: a run Petre asked for himself (his comment, Wake now) starts uncapped (usage pacing step 3).
            (task, folder, model, failed, clicked) => actions.Start(task, folder, model, quiet: true, failed, clicked: clicked),
            trace: ClickTrace.On ? ClickTrace.Write : null);

        // ...and the project assistants (ManagerActions, one per project; the manager session's design,
        // docs/superpowers/specs/2026-11-25-manager-session-design.md, and step 2 of the project assistant design). Each
        // runs through the same ClaudeSessions and opens its window through the same ClaudeTaskActions as a task's session.
        // The shim it names is the deskbar.cmd written above, by its full path, which is what its allow rule matches. The
        // away relay (task c1c79bff), the timed sweep (task 636e2394) and the keeper (task 21fa2d8a) went with the single
        // manager: an assistant sleeps until its project's tasks need the user or he writes to it.
        // THE PROJECT ASSISTANTS (step 2 of the project assistant design; App.Assistants.cs): one ManagerActions per
        // project, built here and kept in step with the projects. The single manager is retired: nothing builds it, and its
        // job still running in the manager folder is stopped once (RetireManager).
        var assistantScheduler = new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher));
        StartAssistants(project => new ManagerActions(manager, claudeSessions, claudeActions, AppPaths.NewStateDir,
            Path.Combine(AppPaths.NewStateDir, ControlCommandLine.ShimName), assistantScheduler,
            trace: ClickTrace.On ? ClickTrace.Write : null, tasks: tasks, inbox: commentInbox,
            // The assistant's wakes and page messages, in the wake ledger (WakeLog above).
            recordWake: wakes!.Record,
            // The task inspector's held messages (task 9a61011a, TaskInspection's HeldWake), read on the UI thread at an
            // Inspect and for the stall wakes; the waker is made before this.
            heldWakes: () => commentWaker?.HeldWakes() ?? [],
            // Its GitHub snapshot (task 9a61011a, TaskInspection's issue checks): the user's assigned issues and the
            // unassigned claude issues of the board's repositories outside Team intake, which the inbox already takes.
            scanIssues: Deskbar.Windows.Claude.GitHubCli.InspectionIssues,
            intakeRepos: () => manager.State.TeamIntakeRepos,
            // Its look at the workflow runs of the project's repositories (task a4dc53da, RunHealth).
            scanRuns: Deskbar.Windows.Claude.GitHubCli.InspectionRuns,
            project: project,
            // A permission question pending on a task wakes its project's assistant (AssistantWakes).
            permissionTasks: TasksAskingPermission));
        RetireManager();

        // ...and the usage investigator (UsageInvestigationActions): its sessions start through the same ClaudeSessions, in
        // the state folder's usage-investigator folder, naming the same shim the manager names; each call in its digest
        // takes its cause from the wake ledger.
        usageInvestigations = new UsageInvestigationActions(manager, tasks!, claudeSessions, claudeActions, AppPaths.NewStateDir,
            Path.Combine(AppPaths.NewStateDir, ControlCommandLine.ShimName), claudeHome, () => wakes!.Entries,
            new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)),
            trace: ClickTrace.On ? ClickTrace.Write : null,
            // The usage audit (UsageInvestigationActions.Audit.cs) reads the usage log's lines and opens its task from the bar.
            usageEvents: () => usageLog?.Events ?? [], openTask: id => tasksBoard?.OpenTask(id));

        // ...and the memory investigator (MemoryInvestigationActions), the same way: its own folder under the state folder, the
        // same shim, and the OS adapter that reads and stops processes (Deskbar.Windows ProcessMemory). Its trips come from
        // ClaudeSessions.MemoryTrips (the memory average, a command Claude Code stopped for memory); ObserveOn posts the
        // hand-off to the dispatcher so a session never starts from inside the load reading's own callback.
        var uiScheduler = new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher));
        lowMemory = new Deskbar.Windows.Monitoring.LowMemoryListener();
        memoryInvestigations = new MemoryInvestigationActions(manager, tasks!, claudeSessions, claudeActions,
            new Deskbar.Windows.Monitoring.ProcessMemory(), AppPaths.NewStateDir,
            Path.Combine(AppPaths.NewStateDir, ControlCommandLine.ShimName),
            uiScheduler,
            trace: ClickTrace.On ? ClickTrace.Write : null,
            lowMemoryHeard: () => lowMemory.Heard);
        claudeSessions.MemoryTrips
            .ObserveOn(uiScheduler)
            .Subscribe(trip => memoryInvestigations?.Trip(trip).Match(
                said => ClickTrace.Write($"memory trip: {trip.Signal} handed to the investigator: {said}"),
                refused => ClickTrace.Write($"memory trip: {trip.Signal} not handed to the investigator: {refused}")));

        // The usage alarm (ClaudeSessions.Alarm.cs; docs/superpowers/specs/2026-11-29-usage-watch-design.md, section 2):
        // its check ties calls to wakes through the same wake ledger, and each trip goes to the investigator, which owns
        // the cooldown and the day's cap and says what it decided. ObserveOn posts the hand-off to the dispatcher, so the
        // investigator never starts a session from inside the reckoning's own callback. Both live as long as the app.
        claudeSessions.WakeEntries = () => wakes!.Entries;
        // The hold (section 3): while reload storm or early limit holds, the pace is 0 for Deskbar's own work
        // and its reason is the pace's "why", on the bar's tooltip and in `deskbar.cmd usage`.
        claudeSessions.PaceHold = claudeSessions.HoldReason;
        claudeSessions.AlarmTrips
            .ObserveOn(new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)))
            .Subscribe(trip => usageInvestigations?.Trip(trip).Match(
                said => ClickTrace.Write($"usage alarm: {trip.Signal} handed to the investigator: {said}"),
                refused => ClickTrace.Write($"usage alarm: {trip.Signal} not handed to the investigator: {refused}")));

        // Windows' "Show flashing on taskbar apps", held off while this copy runs when Settings' box says so, and by
        // default whenever the taskbar auto-hides (AppState.QuietTaskbarChoice, TaskbarFlashing.Wanted;
        // docs/superpowers/specs/2026-11-18-taskbar-flashing-switch-design.md): now, whenever the box changes, and
        // whenever auto-hide is switched in Windows' settings, which no state pulse reports. That last one is a
        // poll: one SHAppBarMessage every few seconds, read on this thread (ObserveOn) like the state.
        //
        // Put back with Sync(false) on every orderly way out (ExitApp, SessionEnding), which dispose this watch
        // first, so a poll tick that lands after the switch was put back cannot take hold again. The StartWith
        // call is also what recovers from a crash: it finds the marker the dead copy left and keeps its value.
        quietTaskbarWatch = manager.StateChanged.Select(_ => 0L)
            .Merge(Observable.Interval(QuietTaskbarPoll).ObserveOn(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)))
            .StartWith(0L)
            .Select(_ => Deskbar.Core.Shell.TaskbarFlashing.Wanted(manager.State.QuietTaskbarChoice, TaskbarFlashingSwitch.TaskbarAutoHides))
            .DistinctUntilChanged()
            .Subscribe(TaskbarFlashingSwitch.Sync);

        // Tasks and workspaces kept in step (design doc above): when a workspace is deleted, the tasks on it are pruned.
        // Subscribed after Start(), so the pulses of loading state do not prune against a half-built list.
        //
        // Threads: manager.StateChanged is pulsed from the virtual-desktop CurrentChanged event, which is raised on
        // a thread of its own, while the task service is UI-thread only. So the prune is queued onto the dispatcher,
        // as the control pipe does; every other way into the service (Load, the control pipe) is already on the UI
        // thread.
        //
        // Pruning frees tasks for good, so when may State.Workspaces lack a workspace that still exists? Reading
        // WorkspaceManager: ids leave the list only in ForgetWorkspace (an explicit delete or a heard desktop close);
        // Reconcile and rebinding rewrite the rows but keep every id, and the state is loaded before this point. The
        // one gap is a start that failed twice (corrupt state.json, already reported to the user), which leaves the
        // list empty. Pruning against that would erase every task, so an empty list is never a reason to prune.
        manager.StateChanged.Subscribe(_ => Dispatcher.InvokeAsync(() =>
        {
            var known = manager.State.Workspaces.Select(w => w.Id).ToHashSet();
            if (known.Count > 0) tasks!.Prune(known);
        }));

        trayIcon = new TaskbarIcon
        {
            // The real app icon, replacing the generic SystemIcons.Application placeholder.
            // IconSource (an ImageSource) rather than Icon (a System.Drawing.Icon): the ico's
            // frames are PNG-compressed, which WPF's icon decoder handles cleanly while
            // GDI+ historically does not. Same file the exe is stamped with, so tray,
            // taskbar and window icons cannot drift apart.
            IconSource = AppIcon,
            // A test build names itself here too (Deskbar task 7dd83c89), so hovering the icon tells it from a release.
            ToolTipText = compatibilityMode ? "Deskbar (compatibility mode)"
                : IsTestBuild ? $"Deskbar {TestBuildLabel}"
                : "Deskbar",
            ContextMenu = TrayMenu.Build(compatibilityMode, OpenManage, ExitApp, CheckForUpdateNow, null, BarToggle(), ReportProblem, RestartApp,
                TestBuildMenu(), claudeAccounts),
            // Petre: "left click gives us the main window, right click gives exit and
            // manage". RightClick only, so a left-click is free to open Settings (wired
            // below) instead of raising the same menu twice.
            MenuActivation = PopupActivationMode.RightClick,
        };
        // Left-click IS the main window now. Settings was previously reachable only through a
        // menu item, which made the app's one real window the least accessible thing in it.
        trayIcon.TrayLeftMouseUp += (_, _) => OpenManage();
        // H.NotifyIcon 2.x creates the shell icon lazily: with no window/XAML tree, a
        // code-built TaskbarIcon never registers with the tray until ForceCreate() is
        // called (see the library's own Wpf.Windowless sample -- found the hard way when
        // the app ran headless with no icon at all). Efficiency mode stays OFF: it puts
        // the process under EcoQoS throttling, and we need WinEvent callbacks handled
        // promptly to re-apply renames and route new windows without visible lag.
        trayIcon.ForceCreate(enablesEfficiencyMode: false);

        // Clicking the notification is what a notification saying "click here to update" has to do.
        // Subscribed ONCE, here, rather than alongside each ShowNotification: routed-event handlers
        // accumulate, so re-adding it per check would run the flow twice after the second check.
        // The update offer, or with no update waiting and no PC main, Settings' GitHub tab (OnBalloonClicked, App.MainPc.cs).
        trayIcon.TrayBalloonTipClicked += (_, _) => OnBalloonClicked();

        // AFTER ForceCreate, necessarily: a balloon needs a registered shell icon to come out of,
        // and announcing an update into a tray icon that does not exist yet is a silent no-op.
        StartUpdateChecks();
        // NOTE: no StateChanged subscription rebuilding this menu any more. It used to be
        // rebuilt on every pulse so the workspace list and the "Show floating bar" checkmark
        // stayed accurate; the menu now holds neither, so it is built once and never needs
        // to change. One fewer thing reacting to every window event.

        // The performance counters, built in compatibility mode too: on a Windows 10 server (task 86c23055) there is no
        // bar to show them, but the machine-busy hold and the load report to the paired client read them all the same,
        // and a server that sends no load report is one the client cannot place sessions on by load.
        systemStats = new Windows.Performance.SystemStats();
        // The machine-busy hold (task c454d19a, ClaudeSessions.MachineBusy.cs) reads the same counters as the bar's stats
        // line, one sample a second, on the UI thread where ClaudeSessions lives. The samples arrive on a pool thread.
        // It lives as long as the app, like the counters.
        systemStats.Samples
            .ObserveOn(new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)))
            .Subscribe(sample => claudeSessions?.ObserveLoad(sample.Cpu, sample.Memory));
        // The load report to the paired client, while this PC is a server and the client takes it (server-first
        // placement PR 2, HostLoadReporter): the same counters, every 15 s and at once when the busy verdict flips.
        // The verdict and the cap are this PC's own, read at each report.
        if (remoteLink is { } reportLink && claudeSessions is { } sessionsForLoad)
            hostLoadReporter = new Deskbar.Hosting.HostLoadReporter(reportLink, systemStats.Readings, ClaudeTallyNow,
                sessionsForLoad.SessionsInTurn, () => manager.State.ClaudeMaxSessionsInEffect, sessionsForLoad.BusyHold, ClickTrace.Write);

        // Task 11 (spec §Floating icon bar): restore the bar's own on/off state across
        // restarts. Gated on !compatibilityMode for the same reason the hotkey is
        // are below -- every icon click calls JumpTo, which needs a real desktop to
        // switch to, and compatibility mode has none.
        // Always shown, no longer conditional on the persisted Visible flag. Petre: "show
        // floating bar doesn't make sense anymore, it's crucial for the app's design." The bar
        // is the only surface that lists windows and jumps to them now, so it starts with the
        // app. AppState.FloatingBar is still read for its POSITION; Visible is retained in the
        // record only so older state.json files keep deserialising, and is ignored.
        // Still gated on compatibility mode: every icon click calls JumpTo, which needs real
        // desktops to switch between.
        if (!compatibilityMode)
        {
            // The volume dial's source, the default playback device's master volume (FloatingBar.Volume.cs).
            // ...and the dock line's, the taskbar's pinned apps (FloatingBar.Pins.cs).
            // ...and the tab counts and sound ring's (FloatingBar.Activity.cs).
            // The screen strips (ScreenStrips), built BEFORE the bar because the bar's Strips reads them, and handed
            // the bar through the field: a strip's right-click and drop are the bar's (OpenStripMenu, DropOnStrip), and
            // no strip is created until the first Reconcile below, by which time the bar exists. The screens are the
            // sweep that numbers them (ScreenLayout.Screens), so a strip's Screen matches Overview.Screens exactly.
            // Ignore and the pin are the bar's own two steps, in the bar's order (see where its hwnd is created).
            var stripSet = new ScreenStrips(
                wanted: () => manager.State.WindowListPlace == WindowListPlace.Screens,
                screens: ScreenLayout.Screens,
                create: NewScreenStrip,
                ignore: hwnd => monitor.Ignore(hwnd),
                // The pin's outcome goes back to the set, which counts a strip as pinned only once this worked and
                // tries a failed one again on the 1 s timer (ScreenStrips.PinIfShown), tracing each failure itself.
                pinToAllDesktops: hwnd => desktops!.Pin(new WindowHandle(hwnd)),
                // What a new strip moves down off its band (ScreenStrips.ClearUnder): the windows the bar knows, minus
                // Deskbar's own (the bar and the strips are not in that list at all, being ignored, and Settings or the
                // detached stats are the app's to place), with the real screen layout, and ScreenLayout.IsShellArranged
                // for the windows the shell sizes itself (maximized OR snapped), which must not be moved.
                windows: () => manager.KnownWindows.Where(w => w.ProcessId != Environment.ProcessId).Select(w => w.Handle).ToList(),
                layout: new ScreenLayout(),
                shellArranged: ScreenLayout.IsShellArranged);
            screenStrips = stripSet;
            // The focus rings (WindowRings): a frame it makes for a maximized or full-screen window takes the strips'
            // two steps, ignored before its first show and pinned to every desktop after it.
            windowRings = new WindowRings(
                ignore: hwnd => monitor.Ignore(hwnd),
                pinToAllDesktops: hwnd => desktops!.Pin(new WindowHandle(hwnd)),
                // The ledger of coloured borders: puts back any an earlier copy left when it was killed or crashed.
                ledgerPath: RingBorderLedger.DefaultPath);
            // Counting Deskbar's open menus from before the first one can open, so the bar, the strips and the tasks panel
            // never climb over one (OwnMenus).
            OwnMenus.Start();
            // And its open tooltips, so each of those climbs lifts them back above itself straight after (OwnToolTips).
            OwnToolTips.Start();
            // And every text box's Ctrl+V, copy and cut, so a clipboard another program holds open (rdpclip over remote
            // desktop) is waited for instead of failing in silence (ClipboardWait, Deskbar-reports #21).
            ClipboardWait.Start();
            floatingBar = new FloatingBar(manager)
            {
                // The pinned workspaces' buttons on Windows' taskbar (TaskbarJumps.cs): pinned to every desktop
                // through the desktop service itself, never PinWindow, which would teach placement memory Deskbar's
                // own windows; left out of the window list like every other window of ours; a click is the switch the
                // bar's rows make.
                TaskbarJumps = new TaskbarJumps(
                    pin: hwnd => desktops!.Pin(hwnd),
                    ignore: hwnd => monitor!.Ignore(hwnd),
                    switchTo: id => manager.Switch(id)),
                Rings = windowRings,
                // Allow / Deny from a task's page: a line whose session waits on a permission question says so.
                Permissions = PermissionDesk,
                // How long ago the last input was, for the asking border (FloatingBar.FocusRing.cs): whether someone is
                // here to see a blink, and whether they clicked or typed in the blinking window.
                SinceLastInput = new InputActivity().SinceLastInput,
                // The tile badge's question (FloatingBar.WindowState.cs): is this window, on that workspace's row, in a
                // tile (Tiler.InTile: the board for the workspace you are on, the Tiler's own rule for any other tiled
                // one). The Tiler is built after the bar, so the lambda reads the field when asked.
                IsTiled = (handle, workspace) => tiler?.InTile(handle, workspace) ?? false,
                // Every task session's folder, for the New workspace dialog's guess at the repos folder until one is
                // stored (WorkspaceFolders.GuessReposFolder, task 6edcc65a). Read when the dialog opens; empty while the
                // task feature is off.
                SessionFolders = () => tasks is { } board
                    ? board.Board.Tasks.SelectMany(t => t.Sessions).Select(s => s.Folder).Where(f => f != "").ToList()
                    : [],
                // The icon menu's "Pin here" / "Unpin" (FloatingBar.Tiling.cs, Tiler.Lock.cs), read the same way.
                TileLockOf = handle => tiler?.TileLockOf(handle) ?? Maybe<bool>.None,
                SetTileLocked = (handle, on) => tiler?.SetTileLocked(handle, on) ?? Result.Failure("Tiling is not running."),
                // "Float this window" and the arrival label's Undo (FloatingBar.ArrivalFlash.cs, Tiler.Float.cs), the same way.
                FloatOf = handle => tiler?.FloatOf(handle) ?? Maybe<bool>.None,
                SetFloating = (handle, on) => tiler?.SetFloating(handle, on) ?? Result.Failure("Tiling is not running."),
                // The tile options pill (FloatingBar.TileOptions.cs, Tiler.Options.cs), read the same way.
                IsTileHere = handle => tiler?.Board.ScreenOf(handle).HasValue ?? false,
                PlaceOfTile = handle => tiler?.PlaceOf(handle) ?? Maybe<Core.Tiling.TilePlace>.None,
                PlaceTile = (handle, where) => tiler?.PlaceTile(handle, where) ?? Result.Failure<Core.Tiling.TilePlaced>("Tiling is not running."),
                Volume = new Windows.Audio.SystemVolume(),
                // ...and the device list its click opens (FloatingBar.Volume.cs).
                AudioOutputs = new Windows.Audio.AudioDevices(),
                // ...and the language switcher's, the keyboard input languages (FloatingBar.Language.cs).
                InputLanguages = new Windows.Input.InputLanguages(),
                Pins =new Windows.Shell.ShellTaskbarPins(),
                // Workspace bookmarks (FloatingBar.Bookmarks.cs): the opener the pipe also uses, the shell lookups a drop
                // and a window's "Bookmark this" ask, and the chips' pictures. ONE favicon fetcher for the app's life (it
                // owns an HttpClient), and the icons it brings kept under %APPDATA%\Deskbar\bookmark-icons (NewStateDir,
                // so DESKBAR_APPDATA is honoured). BookmarkIcons is made here, on the UI thread, whose dispatcher it posts to.
                // Neither redraws the rows when set: TimeToday's init, further down this initializer, makes the one redraw
                // that first draws the chips with the opener (hiding running programs) and these icons. Keep them above it.
                // The same folder also keeps the icons App bookmarks learnt from their apps' windows (AppIconStore), so a
                // chip looks like its app's window after a restart too (task 99f335a6).
                BookmarkIcons = new BookmarkIcons(
                    new Windows.Shell.FaviconStore(Path.Combine(AppPaths.NewStateDir, "bookmark-icons")),
                    new Windows.Shell.FaviconFetcher(),
                    appStore: new Windows.Shell.AppIconStore(Path.Combine(AppPaths.NewStateDir, "bookmark-icons"))),
                BookmarkSources = new Windows.Shell.ShellBookmarkSources(),
                BookmarkOpener = bookmarkOpener,
                Tabs = new BrowserTabs(),
                Sound = new Windows.Audio.AudioActivity(ClickTrace.Write),
                // ...and the now-playing line's: Windows' own media sessions (FloatingBar.Media.cs).
                Media = new Windows.Audio.MediaControl(ClickTrace.Write),
                // ...and the stats line's above it: the counters Task Manager reads (FloatingBar.Stats.cs).
                Stats = systemStats,
                // ...and its right-click "Detach stats into a window": the window of its own (ShowDetachedStats). The
                // first time, it opens at the top right of the main screen, clear of the bar's usual corner.
                DetachStats = () => ShowDetachedStats(manager.State.DetachedStats ?? FirstDetachedStatsPlace()),
                // The tray's own commands, for the bar's background menu, so both menus run the same code.
                AppActions = new FloatingBar.AppCommands(OpenManage, CheckForUpdateNow, ExitApp, () => pendingUpdate, ReportProblem, RestartApp,
                    TestBuildMenu, claudeAccounts),
                // ...and the Search button's: quick find, built further down, so reached through the field.
                OpenFind = () => quickFind?.ToggleFromBar(),
                // ...and the Deskbar Pro reminder line's (FloatingBar.ProReminder.cs): when it is due, what "Get Pro"
                // does, and "Not now", which records today so the line stays away until tomorrow.
                ProReminderDue = () => ProReminderDue(manager),
                GetPro = GetPro,
                DismissProReminder = () => manager.DismissProReminder(DateOnly.FromDateTime(DateTime.Now)),
                // ...and the captions' time today (FloatingBar.WorkspaceTime.cs): the Time tab's own reading
                // of the same tracker, so the two cannot disagree.
                TimeToday = id => timeTracker?.Time.On(id, DateOnly.FromDateTime(DateTime.Now)) ?? TimeSpan.Zero,
                // ...and the screen strips it fills on every rebuild (FloatingBar.Strips.cs).
                Strips = () => stripSet.Current,
                // ...and the task list at the bottom (FloatingBar.TaskList.cs): the same service the control pipe edits,
                // so the two always agree.
                Tasks = tasks,
                // A line's tooltip names its goal, and nothing else on the bar shows goals (goals plan, Task 7). A goal
                // renamed from the pipe repaints the lines.
                GoalTitle = task => goals is { } g ? g.GoalOf(task).Map(goal => goal.Title) : Maybe<string>.None,
                GoalChanges = goals?.Changed,
                // A line's click: to its task's workspace, the switch the rows make (GoToTask below, shared with the
                // tasks window's lines). A note on no workspace never gets here (the bar does nothing for it).
                GoToTask = id => tasks!.Board.Tasks.TryFirst(t => t.Id == id).ToResult($"No task with id {id}").Bind(GoToTask),
                // "+N more" and "All tasks": the tasks panel shown or hidden (TasksBoard.Toggle). The board is built
                // with quick find below, so it is read through the field.
                ToggleTasksPanel = () => tasksBoard?.Toggle(),
                // A kind button above the notes (task a0dabf4c, FloatingBar.KindButtons.cs): the panel on that kind's Inbox
                // tab and section (TasksBoard.ShowKind).
                OpenKind = kind => tasksBoard?.ShowKind(kind),
                // A line's server chip (Deskbar task 5602b339): the panel listing only that server's tasks.
                OpenServer = server => tasksBoard?.ShowOnServer(server),
                // The line for the sessions this PC runs for another PC (FloatingBar.Hosted.cs, task ee0bf0c4).
                HostedSessions = () => remoteHosting?.View ?? Core.Remote.HostedView.Empty,
                OpenHosted = () => tasksBoard?.ShowHosted(),
                MachineOf = MachineOf,
                // The paired servers' load buttons at the right of the stats line (server-first placement PR 2,
                // FloatingBar.ServerLoad.cs): the servers with their last reports, repainted when the link changes, and the
                // tasks panel's server filter for the blue rim. A click is OpenServer above.
                PairedServers = () => remoteLink?.Servers ?? [],
                ServersChanged = remoteLink?.Changed,
                ServerFilter = () => tasksBoard?.ServerFilter ?? Maybe<Guid>.None,
                // No Manager button, dot or manager line on the bar any more (step 2 of the project assistant design): each
                // project's assistant is opened from the project's line in the Inbox. OpenManager, ManagerUnread, ManagerAsks
                // and DismissManagerAnswer stay unwired, which collapses the button, the foot's button and the line.
                // The usage line's audit button (UsageInvestigationActions.Audit): "" this window, "previous" the one before,
                // "explain" the last audit's Haiku explainer. The task's page opens; a refusal shows in a message box.
                AuditUsage = word => (usageInvestigations?.Audit(word is "" or "explain" ? [] : [word], explain: word == "explain", open: true)
                        ?? Result.Failure<string>(ClaudeActionsNotReady))
                    .TapError(error => MessageBox.Show(error, "Deskbar", MessageBoxButton.OK, MessageBoxImage.Information)),
                // The usage line above the footer's buttons (usage pacing step 1, UsageMeter.Line): the last reading
                // ClaudeSessions kept in state.json, in words as of now. Repainted by the subscription after the bar is up.
                // Step 3 adds the pace to it ("pace 3 of 5 · 4 wait", UsageLineNow).
                UsageLine = UsageLineNow,
                // A click on the red "Claude login expired" line (Deskbar task 69214298): the same hidden sign-in as the
                // tray's "Sign in to another account…"; how it ends is said by the SignInEnded subscription.
                SignInClaude = () => claudeAccounts.SignInAnother()
                    .TapError(error => MessageBox.Show(error, "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning)),
                // ...and the session cap's stepper on that line (task c7e0f4d4): the running task sessions, counted by the same
                // rule as ClaudeSessions.Slots (the panel's Claude card used it until it counted working lines), over the SETTING, AppState.ClaudeMaxSessions, which minus
                // and plus change through the method Settings' box and `claude-max-sessions` use. Not over Slots().Cap: since
                // pacing step 3 that is the usage pace under the setting, and stepping from it would turn a pace of 3 under a
                // setting of 8 into a setting of 2 at one click on minus. The pace itself the line already says ("pace 3 of 8").
                // Repainted by the subscription after the bar is up.
                SessionSlots = () => claudeActions?.KnowsActivity == true && claudeSessions is { } capSessions
                    ? Maybe.From(capSessions.Slots() with { Cap = manager.State.ClaudeMaxSessionsInEffect }) : Maybe<ClaudeSlots>.None,
                SetSessionCap = manager.SetClaudeMaxSessions,
                // A task window whose task waits on the user glows as an asking VS Code window does (task 65ddc874,
                // TasksBoard.WindowGlow.cs). Read through the field: the board is built later, with quick find; it asks
                // for a rebuild when the set changes (GlowingWindowsChanged, wired where the board is made).
                TaskWindowAsks = hwnd => tasksBoard?.WindowAsks(hwnd) == true,
                // ...and whether the panel is shown, for that line's "on" look: the relay the panel feeds once it exists.
                TasksPanelShown = tasksPanelShown,
                // A line's single click (Ruling 54): the panel on that task, picked and expanded. A double-click goes.
                // With the Inbox's "Open in windows" ticked (task 2d8215a1), the task's own window instead (OpenTask).
                OpenTaskInWindow = id => tasksBoard?.OpenTask(id),
                // A line menu's "Open in window" (task dca4ebeb): the task in a window of its own (TasksBoard.OpenWindow).
                // Read through the field: the board is built later, with quick find.
                OpenTaskWindow = id => tasksBoard?.OpenWindow(id),
                // A line menu's "Open in a new workspace" (Deskbar task fdbc8832, TasksBoard.OpenInNewWorkspace), read the same way.
                OpenTaskInNewWorkspace = id => tasksBoard?.OpenInNewWorkspace(id),
                // The line menu's "Own workspace" and the offer chip (Deskbar task 683b662c, TasksBoard.OwnWorkspace.cs),
                // and which lines offer it, read once per draw.
                MakeOwnWorkspace = id => tasksBoard?.MakeOwnWorkspace(id),
                // A window the bar saw on a Parked workspace is not counted (Deskbar task 56053a5c).
                OwnWorkspaceOffers = parked => tasksBoard?.OwnWorkspaceOffers(parked) ?? new Dictionary<Guid, int>(),
                // A subtask line menu's "Open parent" (task 54b39c4c): the parent shown in the tasks panel, past any
                // filter that would hide it (TasksBoard.OpenParent). Read through the field, as above.
                OpenParentTask = id => tasksBoard?.OpenParent(id),
                // A Claude line's icon: the VS Code window whose title names the session's folder, by the rule the
                // control pipe's `open` and `attention` use to find a caller's window (RemoteControl.CallerOf,
                // EditorFolder.Best), each window offering its current title and the one it had before a rename. Two
                // windows on the same folder are both VS Code, so the first serves for the icon.
                SessionWindow = SessionWindowOf,
                // A line menu's "Start Claude on this" (Task 9): ClaudeTaskActions.Offer, which may open the folder pick window.
                StartClaude = id => claudeActions?.Offer(id),
                // "Start when there's room" under it (Deskbar task a535cefa): a start that waits its turn for a free slot.
                StartWhenRoom = id => claudeActions?.OfferWhenRoom(id),
                // The bar's Reevaluate asks first inside the usage reserve (task 7b445bda, App.ReserveAsk.cs).
                GoPastReserve = GoPastReserve,
                // The add box's Enter and play button (task 7b17a573; Enter since task 64c9eb8f, Ctrl+Enter before): the
                // same start in the background, with no terminal, and nothing opens (task bb7c200c: the bar's chip lists it).
                StartClaudeInBackground = id => claudeActions?.OfferInBackground(id),
                // The add row's open-in-window button (task 567c28f9): the same start, then the task's own window.
                StartClaudeInBackgroundAndOpen = (id, opened) => claudeActions?.OfferInBackgroundAndOpen(id, opened),
                // The add row's "On this PC" checkbox (Deskbar task 9f8b98d0) shows only while a server is paired.
                ServersPaired = () => remoteLink?.Servers is { Count: > 0 },
                // Whether a plain Enter in the add box starts Claude (task 64c9eb8f): sessions on and a folder to start in.
                EnterStartsClaude = (workspace, parent) => claudeActions?.EnterStartsClaude(workspace, parent) == true,
                // The add chip's "Sort it out" and the line menu's "Sort it out again" (sort-out session design): the short
                // sort-out session in Deskbar's own folder.
                StartSortOut = id => claudeActions?.StartSortOut(id) ?? Task.FromResult(Result.Failure(ClaudeActionsNotReady)),
                // The add chip offers "Sort it out" only while a sort-out session could start (final review, M1).
                SortOutAvailable = () => claudeActions?.CanStartSortOut == true,
                // The row menu's "Folder…" and the New workspace dialog's folder (task 50b61120): store and trust, and a
                // terminal running claude there only when the trust could not be written (task e143f762).
                ChooseClaudeFolder = id => claudeActions?.ChooseWorkspaceFolder(id),
                // The row menu's Folders submenu (Deskbar task fe32c1a1): the folders a task there could be offered, and
                // "Always start here", which stores one as the workspace's folder and trusts it.
                OfferedClaudeFolders = id => claudeActions?.OfferedFolders(id) ?? [],
                // Whether a "Waits to" line on a task is kept current, for the limit's mark on the bar's lines (task ff885580).
                KnowsClaudeActivity = () => claudeActions?.KnowsActivity ?? false,
                // Whether a session of a task has a turn in flight (task f32b14d0): the panel's own test (TasksBoard.Busy,
                // handed workingOf and takingMessage below), so a bar line's spinner and the "working" button follow the
                // session list, as the footer's 1/6 does. Repainted when that list moves.
                ClaudeBusy = task => (claudeActions?.WorkingCount(task) ?? 0) > 0 || (claudeActions?.TakingMessage(task) ?? false),
                ClaudeActivityChanges = claudeActions?.Changed,
                // The "running · pending" chip (task bb7c200c, FloatingBar.RunChip.cs): a start in flight counts as pending,
                // and the last add-box start is lit in the chip's list. Both change with a pulse of Changed above.
                ClaudeStarting = task => claudeActions?.Starting(task) ?? false,
                LastAddStart = () => claudeActions?.LastAddStart ?? Maybe<Guid>.None,
                KeepClaudeFolder = (id, folder) => claudeActions?.KeepWorkspaceFolder(id, folder) ?? manager.SetWorkspaceFolder(id, folder),
                FolderChosen = (id, folder) => claudeActions?.SetUpFolder(id, folder),
                // The add box's "/" list (task 3a872301): the skills Claude Code lists in the folders a task on the chip's
                // workspace would start in (ClaudeTaskActions.NewTaskFolders), through the catalog. Empty while the
                // actions are not built yet.
                WorkspaceSkills = WorkspaceSkillsOf,
                // Whether a line menu offers Open Claude or Start Claude on this (task 6a57f59b): the click's own test.
                // Before the actions exist, a session counts as openable, as it always did.
                OpensClaudeSession = task => claudeActions?.CanOpen(task) ?? true,
                // A tick on a task Claude is still working on (task 37cd7081): ClaudeTaskActions.StopAndClose, which closes
                // it and then stops its background sessions.
                StopClaudeAndClose = id => tasks!.Board.Tasks.TryFirst(t => t.Id == id).ToResult($"No task with id {id}")
                    .Bind(task => claudeActions?.StopAndClose(task) ?? Result.Failure(ClaudeActionsNotReady)),
                // Whether a window is on the desktop in front, for the task list's keyboard hand-back, which must never
                // switch desktops: a window pinned to every desktop is, one on the current desktop is, and any failure
                // to ask counts as no, so a doubt keeps the keyboard where it is rather than moving Petre.
                OnCurrentDesktop = OnDesktopInFront,
            };
            // The bar's hwnd is created HERE, before it is ever shown, for two reasons that
            // both hang off the same handle:
            //
            //   1. monitor.Ignore -- WindowMonitor no longer hooks with
            //      WINEVENT_SKIPOWNPROCESS (Petre: "why isn't the taskspaces window in the
            //      floating window?"), so without this the bar would list ITSELF, and since
            //      we pin it below, it would list itself in the pinned row forever. Must
            //      happen before the first Show(), or that first EVENT_OBJECT_SHOW slips
            //      through and the bar acquires a permanent row for itself.
            //   2. PinFloatingBar -- which needed a real handle anyway, and previously had
            //      to guard against being called too early.
            //
            // EnsureHandle() is safe this early: AllowsTransparency/WindowStyle are set in
            // XAML and applied by InitializeComponent, which the constructor above ran.
            var barHwnd = new WindowInteropHelper(floatingBar).EnsureHandle();
            monitor.Ignore(barHwnd);

            // #173. Both ways in arrive here: the button on the bar and either menu item raise
            // MinimizeRequested, and App is what owns the window that holds the taskbar button --
            // that window has to be registered with Ignore and pinned across desktops, and neither
            // is the bar's business.
            floatingBar.MinimizeRequested += MinimizeBar;

            barHandle = barHwnd; // for the pin below, which cannot happen until the bar is shown

            // Visible is read again after years of being written and ignored (see FloatingBar.Save).
            // A file written by an older build has it true, which is the state those builds were
            // always in, so an upgrade starts exactly where it left off.
            if (manager.State.FloatingBar is { Visible: false })
                StartMinimized();
            else
                ShowBarAndPin();

            // The screen strips, now that the bar exists to fill them. Whether the bar came up shown or minimized: the
            // strips are the window list and stay while the bar is behind its taskbar button (spec, "What it does").
            //
            // Three moments reconcile them: here at start; the setting changing (every way of changing it, the menu,
            // Settings or `window-list`, lands in the state, so the state stream is the one place to follow it, and only
            // a change of the on/off answer reconciles, not every window pulse); and the bar's settled display layout,
            // the same 1.2 s debounce the bar acts on, so a burst of display changes is acted on once, on its last
            // arrangement. Each reconcile that made or closed a strip asks the bar to rebuild, so a new strip gets its
            // tabs and a closed one's windows go back to the bar's own list. Dispatcher.Invoke for the state stream
            // as the bar's own subscription does: it runs inline on this thread and marshals from any other.
            //
            // None of the three is wrapped here, on purpose: Reconcile catches and traces every throw itself (see
            // ScreenStrips.Reconcile), so a display change cannot take the app down through any of them, and a throw
            // cannot stop the state pulse reaching the subscribers after this one.
            stripSet.Changed.Subscribe(_ => floatingBar.RequestRebuild());
            manager.StateChanged
                .Select(_ => manager.State.WindowListPlace == WindowListPlace.Screens)
                .DistinctUntilChanged()
                .Subscribe(_ => floatingBar.Dispatcher.Invoke(stripSet.Reconcile));
            floatingBar.LayoutSettled.Subscribe(_ => stripSet.Reconcile());
            stripSet.Reconcile();

            // The bar's usage line (usage pacing step 1, FloatingBar.InboxFooter.cs) changes its words when a reading lands,
            // which pulses the state (WorkspaceManager.RecordUsage), and when a window's reset time passes, which nothing
            // pulses: so the words are worked out on every pulse and once a minute, and the footer is repainted only when
            // they differ from the last. Maybe's equality compares the words.
            // Usage pacing step 3: the pace and the count of waiting work are in the words too, and they change between
            // readings (a queued start, a freed slot), so the words are worked out every ClaudeSessions.Poll. On the UI
            // thread, where the pace is kept (ClaudeSessions.CurrentPace).
            Observable.Interval(ClaudeSessions.Poll)
                .Select(_ => System.Reactive.Unit.Default)
                .Merge(manager.StateChanged)
                .ObserveOn(new System.Reactive.Concurrency.SynchronizationContextScheduler(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher)))
                .Select(_ => UsageLineNow())
                .DistinctUntilChanged()
                .Subscribe(_ => floatingBar.Dispatcher.InvokeAsync(floatingBar.RepaintUsage));

            // The session cap's stepper on the same line (task c7e0f4d4): its running count moves with each read of Claude
            // Code's session list (ClaudeSessions.Live, every poll) and its cap with the state (a step, Settings' box, the
            // pipe). The bar compares with what it shows and repaints only on a change (FloatingBar.RepaintSessionCap).
            // The count also moves with the hooks' turn marks, which pulse neither, so a session that just ended its turn
            // can read as running until the next poll, at most 15 seconds.
            (claudeSessions?.Live.Select(_ => System.Reactive.Unit.Default) ?? Observable.Empty<System.Reactive.Unit>())
                .Merge(manager.StateChanged.Select(_ => System.Reactive.Unit.Default))
                .Subscribe(_ => floatingBar.Dispatcher.InvokeAsync(floatingBar.RepaintSessionCap));

            // The stats window the last session left detached comes back where it was.
            if (manager.State.DetachedStats is { Shown: true } detached) ShowDetachedStats(detached);

            // Petre: "if i activate the taskbar, it hides the floating window". Topmost is a
            // shared band, not a rank, so the taskbar (and StartAllBack's menu) climbs over
            // the bar the moment it is activated. Reclaiming the top of the band on every
            // foreground change is the fix -- see FloatingBar.ReclaimTopmost. Subscribed here
            // rather than inside the bar because the monitor is the composition root's to hand
            // out, and the bar has no business knowing what a WinEvent hook is.
            //
            // The screen strips join it, and FIRST, so the bar is the last window put at the top of the band: a floating
            // bar dragged up over a strip stays above it. Never gated on the bar being visible, which the bar's own
            // ReclaimTopmost is: the strips stay while the bar is minimized and must keep their place then too.
            monitor.ForegroundChanged.Subscribe(_ => floatingBar.ReclaimStripTopmost());
            monitor.ForegroundChanged.Subscribe(_ => floatingBar.ReclaimTopmost());

            // The same stream tells the bar's Start and tray buttons which shell flyout is open, so a click
            // on Start while the Start menu is up closes it rather than opening it again (FloatingBar.Shell.cs).
            monitor.ForegroundChanged.Subscribe(floatingBar.NoteForeground);

            // The manager's window coming to the front is the user reading its answer (task 2c5de076): the manager line
            // that asked them to come and read it goes, as a click on the Manager button takes it (ManagerQuestion.Seen).
            // An open question stays, since only a reply settles that.
            // Each project's assistant the same way (App.Assistants.cs, AssistantWindowInFront).
            monitor.ForegroundChanged
                .Where(hwnd => ManagerWindowAt(new WindowHandle(hwnd)))
                .Subscribe(hwnd => AssistantWindowInFront(new WindowHandle(hwnd)));

            // The task of the Claude window in front is the selected one (task 4846fde1, Petre: "active claude terminal
            // window should highlight the current task in deskbar"). Bringing forward a terminal Deskbar opened on a
            // task's session selects that task, so its line is lit on the bar and in the tasks panel just as a click on
            // it would light it (TaskSelection). Any other window leaves the selection alone: switching to a browser
            // does not take away the task he was looking at. ClaudeTaskActions.TaskOfWindow says which task, if any.
            //
            // The line is then scrolled into view (Petre: "when highlighting in the main bar, it should scroll to the task
            // as well"). The bar does it by itself on any change of selection (FloatingBar.BringSelectedIntoSight); the
            // tasks panel, while open, only here (TasksBoard.Reveal), as little as it takes, so a line already in view
            // stays put. Not on the panel's own clicks: a clicked line is in view, and sliding the list under the
            // pointer is how clicks get lost (#48).
            //
            // Not when the window is in front because the bar handed the keyboard back to it after an add (task ee75f046,
            // FloatingBar.KeyboardHandedBackTo): the note just added is the selected task then, and the terminal Petre
            // was typing in must not take the selection straight back from it.
            //
            // Asked again while the window stays in front, whenever the manager may have learned it (TerminalInFront, task
            // 6bb3dac6): a terminal just opened from a task's Open Claude comes to the front before Deskbar knows the
            // window, so the first ask found nothing. The window events that teach the manager a window, plus its
            // StateChanged, which the 5 s repair pulses when it adopts a window with no event at all. Subscribed here,
            // after manager.Start, so the manager has handled the same event before TaskOfWindow looks for the window.
            //
            // The body is guarded like WorkspaceManager.OnWindowEvent: an exception reaching the subscription would end
            // it, and the terminal would never select its task again until a restart.
            Deskbar.Core.Tasks.TerminalInFront.Tasks(
                    monitor.ForegroundChanged.Where(hwnd => !floatingBar.KeyboardHandedBackTo(hwnd)),
                    monitor.Events
                        .Where(e => e.Kind is WindowEventKind.Appeared or WindowEventKind.TitleChanged or WindowEventKind.Activated)
                        .Select(_ => System.Reactive.Unit.Default)
                        .Merge(manager.StateChanged),
                    hwnd => claudeActions?.TaskOfWindow(new WindowHandle(hwnd)) ?? Maybe<Guid>.None,
                    ClickTrace.Write)
                .Subscribe(id =>
                {
                    try
                    {
                        floatingBar.Selection.Select(id);
                        tasksBoard?.Reveal();
                    }
                    catch (Exception ex)
                    {
                        ClickTrace.Write($"terminal in front: selecting task {id} threw {ex.GetType().Name}: {ex.Message}");
                    }
                });

            // A window dragged by its own title bar, for dropping it on a workspace row (Petre: "can i drag
            // and drop the current window, with its header, to the workspace?"). The start and end of the
            // drag, handed to the bar for the same reason as above: the monitor is this root's to hand out.
            // The hooks run out of context, on this thread, so no marshalling is needed.
            monitor.Events
                .Where(e => e.Kind is WindowEventKind.MoveStarted)
                .Subscribe(e => floatingBar.OnWindowDragStarted(e.Window.Handle));
            monitor.Events
                .Where(e => e.Kind is WindowEventKind.Moved)
                .Subscribe(e => floatingBar.OnWindowDragEnded(e.Window.Handle));
            // Every minimize and restore, into the trace only (see FloatingBar.MinimizeTrace.cs).
            monitor.Events
                .Where(e => e.Kind is WindowEventKind.MinimizeChanged)
                .Subscribe(e => floatingBar.NoteMinimizeEvent(e.Window.Handle));

            // ...and a 1s timer, because the event alone is not enough. Petre: "taskbar makes
            // its way over the floating window if i click the taskbar twice, so maybe you could
            // be resetting the topmost position of the float every second or so". Exactly right:
            // the SECOND click changes no foreground window, so no event fires, while the shell
            // still re-raises the taskbar within the band.
            //
            // Its own timer rather than a job on the 5s sweep: the sweep also enumerates every
            // window and re-asserts every drifted title, and none of that wants to run five
            // times more often just to keep one z-order claim fresh.
            var topmost = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            topmost.Tick += (_, _) =>
            {
                // The screen strips on the same beat, first for the reason given at the foreground subscription: each
                // strip's guard (the shell can stop holding a strip without a word, as for the docked bar), its topmost
                // re-assertion, and the pin for a strip first shown after its dock. Not gated on the bar's visibility.
                // Tick catches and traces its own throws, per strip (ScreenStrips.Tick), so the bar's lines below
                // always run.
                stripSet.Tick();
                floatingBar.ReclaimTopmost();
                // The maximized and tile badges follow a maximize, a restore or a new tile within a second: a rebuild
                // only when a badge drawn is out of date (FloatingBar.WindowState.cs).
                floatingBar.RefreshWindowFits();
                // Docked, the strip is checked on the same beat: the shell can stop holding it without a word
                // (see FloatingBar.KeepDockedStrip). One GetMonitorInfo a second, and nothing more unless lost.
                floatingBar.KeepDockedStrip();
                // ...and the tasks panel's, after the bar's, on the same beat (TasksPanel.Keep: the same SettleFor and
                // RetryEvery clocks, and a repair registers the panel afresh, so behind the bar again), and its place at
                // the top of the topmost band, which the taskbar and the Start menu climb over as they do over the bar.
                // Read through the field: the panel is built further down, with quick find.
                tasksPanel?.Keep();
                tasksPanel?.ReclaimTopmost();
                // The manager's dock after the panel's, for the same reason, and its terminal put back if moved (ManagerDock.Keep).
                managerDock?.Keep();
                // ...and the manager's own docked panel (task 71aae045), kept and re-asserted as the tasks panel is.
                managerPanel?.Keep();
                managerPanel?.ReclaimTopmost();
                // Petre: "i want to always refresh what's the active window, i can't afford to
                // think that one window is active and another being highlighted."
                //
                // Rides THIS timer rather than the 5s sweep, even though it is a drift repair
                // and the sweep is where drift repairs live. Two reasons. It is O(1) -- a
                // GetForegroundWindow and a dictionary lookup, pulsing only when the answer
                // actually changed -- so the argument above for keeping the sweep's heavy jobs
                // at 5s simply does not apply to it. And the cost of being wrong is paid by
                // eyes: a highlight pointing at the wrong window is misinformation, not a
                // missing feature, so up to five seconds of it is far worse than up to one.
                manager.ResyncActiveWindow();
                // ...and which shell flyout the bar shows as open, which an event can also leave wrong: Esc shuts Start, Windows gives
                // the foreground to the bar itself, whose windows the monitor never reports, and nothing says the flyout is gone
                // (FloatingBar.ResyncShellFlyouts). Three field reads unless the bar shows one open.
                floatingBar.ResyncShellFlyouts();
                // ...and serve any rebuild the bar postponed while a mouse button was down. It
                // flushes those on mouse-up, but a drag has no mouse-up to flush from -- the OLE
                // drag loop eats it -- so without a heartbeat a dropped window stayed drawn in
                // its old row until something unrelated happened to pulse.
                floatingBar.FlushIfIdle();
            };
            topmost.Start();
        }

        // The first real Pro verdict, read now because the bar's hwnd exists from here on and a Store
        // context in a desktop app is tied to a window (Entitlement, StoreLicence). Until it lands,
        // Entitlement.Current holds the provisional answer. In compatibility mode there is no bar and
        // barHandle is zero, which StoreContextHolder handles by leaving the context untied to a window (a
        // licence read needs none). Fire-and-forget:
        // RefreshAsync never throws, and startup does not wait on the Store.
        //
        // The Tiler is built first, so the Refresh that follows this first verdict has a Tiler to reach.
        StartTiling();
        RefreshEntitlement();

        // The hover-to-peek switcher panel USED to be summoned from here, with a 400ms
        // DispatcherTimer, a drift radius to reject drive-by cursor passes, and a proximity
        // keep-alive poll inside the panel. All of it is gone, along with the panel itself.
        //
        // Petre: "no switcher panel required on hover either", "we already have a nice way to
        // move windows across workspaces". Every job the panel did is now done by a surface
        // that is permanently on screen or one left-click away:
        //   see every window across workspaces -> the floating bar
        //   jump to a window                   -> bar icons
        //   drag windows between workspaces    -> bar rows, and Settings' Windows tab
        //   switch workspace                   -> bar row labels, and the Win+Ctrl+Tab switcher
        //   rename / pin / restore             -> bar icon right-click, Settings' Windows tab
        //
        // The deletion was cheap for one specific reason: the panel and Settings' Windows tab
        // already shared ONE control (WindowGroupsView), built that way in Task 10 so they
        // could not drift apart. Removing the panel left that control untouched in Settings, so
        // grouped drag-and-drop window management survived intact.

        // The app's ONE global chord: the Alt+Tab-style workspace switcher, Win+Ctrl+Tab by
        // default. Petre: "i don't think we need ctrl+alt and those, ctrl+tab is good enough" --
        // Ctrl+Alt+arrows and Ctrl+Alt+1..9 are gone, and HotkeyService's header records why.
        //
        // Gated on !compatibilityMode: the switcher ends in manager.Switch, which needs a real
        // desktop to switch to, and compatibility mode has none.
        //
        // ...and gated on the BAR existing, which is a real dependency rather than a null check
        // for the compiler's benefit: the gesture draws its candidate ring on the bar's rows and
        // anchors its picker against the bar, so without one there is nothing for it to drive.
        // Both are created under the same !compatibilityMode condition above, so this never
        // actually excludes anything -- but writing it as a pattern rather than a `!` says why
        // the pair travel together, and a suppression would only have said "trust me".
        if (!compatibilityMode && floatingBar is { } bar)
        {
            // Win+Ctrl+Tab (the configured chord) walks workspaces in most-recently-used order
            // while the modifiers stay held, and switches on release -- Alt+Tab's gesture,
            // applied to workspaces rather than windows.
            // Ignored by the monitor for the same reason the floating bar is: it is our own
            // chrome, and now that the hooks see our process it would otherwise appear in
            // the bar as a window every time it flashed up.
            // WorkspaceManager.SwitcherShortcut has already fallen back to the default for
            // anything unusable, so this parse cannot realistically fail -- but Parse returns
            // a Result, and inventing a value on failure here would hide a real bug behind a
            // silently different shortcut. Taking .Value is the honest reading.
            boundSwitcher = Chord.Parse(manager.SwitcherShortcut).Value;
            // Handed the bar as well as the manager: the gesture lights the bar's rows AND
            // anchors its picker against it (Petre: "show the previous list but ONLY next to the
            // floating window"). Ignored by the monitor for the same reason the bar is -- it is
            // our own chrome, and the hooks see our process.
            switcher = new WorkspaceSwitchGesture(manager, boundSwitcher, bar);
            monitor.Ignore(switcher.EnsureHandle());

            // QUICK FIND (docs/superpowers/specs/2026-11-04-quick-find-design.md): a box that finds any window,
            // browser tab or VS Code tab on any workspace. Its facts come from QuickFindSources: places from the
            // bar's own overview, tab titles from the bar's tab reader (none in compatibility mode, where there is
            // no bar), Enter through the same JumpTo the bar's icons use. Its window is ignored by the monitor like
            // the switcher's, so quick find never finds itself.
            var findActivator = new WindowActivator();
            // Launch rows (pull request C): the Start menu, read off the UI thread and kept a minute, and which
            // paths exist, remembered for a minute so the per-second refresh does not touch the disk again for
            // one path, and then forgotten, so a file created or deleted since is seen (final review, M4: never
            // cache an answer that can change for good).
            var startMenu = new StartMenuCache();
            startMenu.RefreshIfStale();
            var exists = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var existsSince = DateTime.UtcNow;
            Func<string, bool> pathExists = argument =>
            {
                if (DateTime.UtcNow - existsSince > TimeSpan.FromMinutes(1))
                {
                    exists.Clear();
                    existsSince = DateTime.UtcNow;
                }
                return exists.GetOrAdd(argument, a => QuickFindSources.LocalPathExists(a, p => System.IO.File.Exists(p) || System.IO.Directory.Exists(p)));
            };
            quickFind = new QuickFind(new QuickFindWindow(),
                // Workspace bookmarks too (Deskbar task 147fc721): the ones whose chips show, opened by Enter through the
                // same BookmarkOpener the chips use, so Enter switches to the bookmark's workspace and starts it there.
                () => QuickFindSources.Open(manager, floatingBar?.Tabs)
                    .Concat(QuickFindSources.Bookmarks(manager, bookmarkOpener.ShowingNow()))
                    .Concat(QuickFindSources.Launchable(manager, startMenu.Apps, pathExists,
                        floatingBar?.OpenAppIds ?? new HashSet<string>()))
                    .ToList(),
                () => QuickFindSources.Recent(manager),
                result => QuickFindSources.Go(manager, findActivator, floatingBar?.Tabs, result, bookmarkOpener.Open),
                place => QuickFindSources.ColourOf(manager, place),
                // A bookmark row wears its chip's picture. A picture still on its way (a favicon being fetched) needs no
                // callback: the box redraws every second while open and asks again.
                result => QuickFindSources.IconOf(result, (workspace, bookmark) =>
                    floatingBar is { } bar && manager.BookmarkOf(workspace, bookmark) is { HasValue: true } found
                        ? bar.BookmarkIcons.For(found.Value, () => { })
                        : null),
                // Fresh tab titles on open and while open: queued for the reader's own thread, never waited on.
                refresh: () =>
                {
                    floatingBar?.Tabs?.Refresh(manager.KnownWindows);
                    startMenu.RefreshIfStale();
                },
                // A `deskbar find` from a terminal has no foreground right; the activator's path gets the box
                // focus anyway, the same one the bar's icons use to bring a window forward.
                bringForward: hwnd => findActivator.Activate(new WindowHandle(hwnd)),
                // Ctrl+Shift+Enter (Deskbar task 293be41a): the row's program run as administrator, found through the same
                // Start menu list the launch rows come from.
                goAsAdmin: result => QuickFindSources.GoAsAdmin(manager, startMenu.Apps, result));
            monitor.Ignore(quickFind.EnsureHandle());
            boundQuickFind = Chord.Parse(manager.QuickFindShortcut).Value;

            // THE TASKS PANEL (TasksBoard, TasksWindow, TasksPanel; docs/superpowers/specs/2026-11-22-tasks-board-design.md
            // for the board, docs/superpowers/specs/2026-11-23-tasks-panel-design.md for the panel): every task, open and
            // closed, and its comments, in a full-height panel docked just inside the bar, toggled by the bar's "All
            // tasks" and shown or hidden by `tasks-window show|hide`. The same TaskService as the bar's list and the
            // control pipe, so all three agree. It was a floating window until the tasks panel plan's Task 6.
            //
            // PART OF THE BAR NOW, SO NOT LISTED ON IT. The floating window was listed on the bar like any app window
            // (2026-11-23, "give it a proper icon in the workspaces so i can take it to the correct place"), so it could
            // be found and dragged to another workspace. The panel is docked beside the bar and pinned to every desktop,
            // so there is nothing to find or drag: its handle opts out of the window list the way the bar's own does,
            // BEFORE its first show, or that first EVENT_OBJECT_SHOW slips through and the bar acquires a row for it.
            var tasksWindow = new TasksWindow
            {
                // The sessions this PC runs for another PC (TasksWindow.Hosted.cs, task ee0bf0c4): a terminal attached here,
                // and the worktree in File Explorer. Nothing else: the other PC owns those tasks.
                OpenHostedClaude = OpenHostedClaude,
                OpenHostedFolder = folder => Deskbar.Windows.Processes.DetachedLauncher.Start("explorer.exe", [folder], null)
                    .TapError(e => ClickTrace.Write($"hosted: {folder} not opened: {e}")),
            };
            var tasksHwnd = new WindowInteropHelper(tasksWindow).EnsureHandle();
            monitor.Ignore(tasksHwnd);
            // Its app bar answers the bar's strip notices (TasksPanel: it registers after every registration of the
            // bar's, so the bar stays the outer strip), and says whether it is shown, which the bar's "All tasks" draws.
            // The tray overflow the bar knows is in front, so the panel's 1 s re-assert steps behind the hidden-icons flyout
            // as the bar's does (TasksPanel.ReclaimTopmost). The timer runs the bar's ReclaimTopmost first, which reads the
            // foreground and settles this value, so the panel sees the answer of the same tick.
            // The bar's handle too: the panel's place in the topmost band is directly behind the bar, so a floating bar
            // parked on the edge the panel docks on stays over its own panel (TasksPanel.BehindTheBar).
            // The windows it moves off a strip it has just taken (TasksPanel.ClearUnder, task cafaae24): the bar's known
            // windows minus Deskbar's own, as the screen strips take them, and of those only the restored ones the snapshot
            // lists: not minimized, not maximized or snapped (the shell sizes those, ScreenLayout.IsShellArranged), and not
            // in a tile on the desktop in view (the Tiler re-lays its grid itself when the work area changes, and a move of
            // ours would read to it as a drag). Nudge keeps each one's z-order and focus.
            //
            // The manager's terminal is not one of them while the dock follows it (task f171bca6, ManagerDock.Follows): it
            // is docked inside the panel on purpose, and the dock below takes the same list for its own strip, where the
            // terminal is exactly what belongs there. Not followed (its pin never worked), it is moved like any window.
            var panelLayout = new ScreenLayout();
            IReadOnlyList<(WindowHandle Window, WindowRect Rect)> RestoredUnderStrips()
            {
                var facts = panelLayout.Snapshot();
                return manager.KnownWindows
                    .Where(w => w.ProcessId != Environment.ProcessId && !(managerDock?.Follows(w.Handle) ?? false))
                    .Select(w => w.Handle)
                    .Where(w => facts.ZOrder.ContainsKey(w) && !facts.Minimized.Contains(w) && !ScreenLayout.IsShellArranged(w)
                                && !(tiler?.Board.ScreenOf(w).HasValue ?? false)
                                // While the Tiler is held at start (its HELD AT START, task 848f34a0) its board is empty,
                                // so a window of a tiled workspace is passed over the same way: nudged now, it would give
                                // the first fill a frame that is not its tile's.
                                && !(tiler is { Held: true } && manager.WorkspaceOf(w)
                                    .Map(ws => Core.Tiling.TilingGate.Acts(ws, Core.Tiling.TilingGate.Allowed(Entitlement.Current.IsPro)))
                                    .GetValueOrDefault(false)))
                    .SelectMany(w => panelLayout.RectOf(w).Map(rect => (Window: w, Rect: rect)).ToList())
                    .ToList();
            }
            tasksPanel = new TasksPanel(tasksWindow, bar.Strip)
            {
                OverflowInFront = () => bar.OverflowInFront,
                BarWindow = () => bar.Hwnd,
                RestoredWindows = RestoredUnderStrips,
                Nudge = panelLayout.Nudge,
            };
            tasksPanel.Shown.Subscribe(tasksPanelShown);
            // PINNED TO EVERY DESKTOP once, after its first show, like the bar and the detached stats window (see
            // ShowDetachedStats): a window that has never been shown is on no desktop and cannot be pinned. The panel
            // shows itself (on the bar's notice), so the first time it becomes visible is the moment. Queued rather than
            // done inside IsVisibleChanged, which fires in the middle of the panel's own dock: the pin is a COM call that
            // pumps messages. A failure is traced and tried again shortly (PinWhenShown, task b62c4472), and the next show
            // tries again after that; meanwhile the panel stays on the desktop it was shown on.
            PinWhenShown(tasksWindow, tasksHwnd, "tasks panel");
            // THE MANAGER'S DOCK (task f171bca6, ManagerDock): a strip just inside the tasks panel, or just inside the bar
            // while the panel is closed, holding the manager's terminal; reserved only while that window is open. Its app
            // bar sits on a transparent, click-through placeholder of Deskbar's own, kept off the bar's window list and
            // pinned to every desktop after its first show, as the panel's window is.
            var dockWindow = ManagerDock.Placeholder();
            var dockHwnd = new WindowInteropHelper(dockWindow).EnsureHandle();
            monitor.Ignore(dockHwnd);
            managerDock = new ManagerDock(dockWindow, bar.Strip, tasksPanel, manager, RestoredUnderStrips, panelLayout.Nudge);
            PinWhenShown(dockWindow, dockHwnd, "manager dock");
            // THE MANAGER'S OWN DOCKED PANEL (task 71aae045, TasksBoard.ManagerDock.cs): a second tasks window that draws only
            // the manager's page, on a strip that follows the bar's and the tasks panel's registrations exactly as the
            // terminal's dock above does, so it sits just inside the tasks panel (just inside the bar while that is closed).
            // Kept off the bar's window list and pinned to every desktop after its first show, as the tasks panel is.
            var managerWindow = new TasksWindow { ManagerOnly = true, Title = "Deskbar manager" };
            var managerHwnd = new WindowInteropHelper(managerWindow).EnsureHandle();
            monitor.Ignore(managerHwnd);
            managerPanel = new TasksPanel(managerWindow, bar.Strip.Merge(tasksPanel.Registered))
            {
                Name = "manager panel",
                ClampWidth = Core.Tasks.ManagerDockLayout.Clamp,
                OverflowInFront = () => bar.OverflowInFront,
                BarWindow = () => bar.Hwnd,
                RestoredWindows = RestoredUnderStrips,
                Nudge = panelLayout.Nudge,
                // While it covers (task 4c4a78ce) it registers nothing, so the shell's full-screen notice reaches it through the bar.
                BarFullScreen = () => bar.FullScreenAppOpen,
            };
            PinWhenShown(managerWindow, managerHwnd, "manager panel");
            var tasksActivator = new WindowActivator();
            tasksBoard = new TasksBoard(tasksWindow, tasksPanel, tasks!, manager, GoToTask,
                // The chips wear the colour the bar's rows wear (its last rebuild's rail colours).
                colourOf: id => floatingBar?.WorkspaceAccent(id),
                // The task Petre picked (ruling 21): the bar's selection, so a pick in either view shows in both.
                selection: floatingBar?.Selection,
                // The goals (goals plan, Task 6): a line's More menu "Goal" and the goal filter, while goals exist.
                goals: goals,
                // A task's Claude sessions (Task 9): the thread's list and its Open buttons, "Start Claude on this" on the
                // line menu and in the thread, and a redraw whenever `claude agents --json` gives a new list.
                sessionsOf: task => claudeActions?.SessionsOf(task) ?? [],
                startClaude: id => claudeActions?.Offer(id),
                // "Start when there's room" under it (Deskbar task a535cefa): the same folder pick, then a start that
                // waits its turn for a free slot, as `task start <id>` does.
                startWhenRoom: id => claudeActions?.OfferWhenRoom(id),
                // The new-task window's "Add and start Claude" (task 7b17a573, once the panel's add box's Enter and play
                // button): the same start in the background, with no terminal, and nothing opens (task bb7c200c: the bar's
                // chip lists it).
                startClaudeInBackground: id => claudeActions?.OfferInBackground(id),
                // A line menu's "Sort it out (again)" (sort-out session design): the short sort-out session on that task.
                startSortOut: id => claudeActions?.StartSortOut(id) ?? Task.FromResult(Result.Failure(ClaudeActionsNotReady)),
                // A paired server's machine name for the server chips (Deskbar task 5602b339): MachineOf.
                machineOf: MachineOf,
                // And the paired servers, for the machine chips of the Inbox's workspace row (Deskbar task 5602b339).
                servers: () => remoteLink?.Servers.Select(s => s.Id).ToArray() ?? [],
                // The start-again question's buttons after a hosted session's silent end (Deskbar task 6841a606): pin the
                // task here or to the server, settle the question and start it, as his own start in the task's folder.
                // And the MCP servers' question a session waits on at its start (Deskbar task e0324eb0, McpQuestions).
                deskbarAnswer: (id, option) => (hostedStarts is { } hosted && claudeActions is { } actions
                        ? hosted.AnswerStartAgain(id, option, actions.StartForComment)
                        : Maybe<Result>.None)
                    .Or(() => mcpQuestions?.Answer(id, option) ?? Maybe<Result>.None)
                    // The folder trust question a refused start asks (Deskbar task 9b507251, TrustQuestion): trust and start again, or not.
                    .Or(() => claudeActions?.AnswerTrust(id, option) ?? Maybe<Result>.None)
                    // A dialog read off a session's screen (Deskbar task bf518019, ScreenQuestions).
                    .Or(() => screenQuestions?.Answer(id, option) ?? Maybe<Result>.None),
                // Its checkbox card (Deskbar task 8495fd3e): the servers to tick, and the ticked ones carried out.
                mcpServers: id => mcpQuestions?.ServersOf(id) ?? [],
                mcpPick: (id, ticked) => mcpQuestions?.Pick(id, ticked) ?? Result.Failure(Core.Tasks.McpQuestion.NoLongerWaits),
                // One usage pace per redraw instead of one per row (Deskbar task 2a1368dd, ClaudeSessions.DrawPass).
                drawPass: () => claudeSessions?.DrawPass() ?? System.Reactive.Disposables.Disposable.Empty,
                // One redraw per burst of background pulses (Deskbar task 2241c4ac, TasksBoard.Coalesce.cs): queued at
                // DataBind, below the Normal-priority pulses already queued (so they join it) and above Render (so the
                // change still lands in the frame it happened in).
                redrawLater: redraw => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind, redraw),
                // The comment boxes' "/" list of skills (task 29bdd158): the skills where the task's session runs.
                taskSkills: TaskSkillsOf,
                taskMentions: TaskMentionsOf,
                // A tick on a task Claude is still working on (task 37cd7081): closed, then its sessions stopped.
                stopClaudeAndClose: task => claudeActions?.StopAndClose(task) ?? Result.Failure(ClaudeActionsNotReady),
                openSession: (task, session) => claudeActions?.OpenSession(task, session) ?? Result.Failure(ClaudeActionsNotReady),
                sessionsChanged: claudeActions?.Changed,
                // How many of a task's live sessions Claude is busy in, by the same latest list (tasks panel plan,
                // Task 8): their squares wear a halo. 0 before the first list; each new list pulses sessionsChanged
                // above, which redraws a line whose count moved.
                workingOf: task => claudeActions?.WorkingCount(task) ?? 0,
                // A task whose session Deskbar is taking a message to shows Claude working from the comment on (task
                // 573d3323), not once the list catches up; sessionsChanged above pulses when it starts and ends.
                takingMessage: task => claudeActions?.TakingMessage(task) ?? false,
                // What Deskbar is doing to a session that cannot run yet (Deskbar task 05ff383d): compacting or waking it.
                // The page's working line says it, where the session's transcript has nothing to show.
                wakeStepOf: task => claudeActions?.WakeStep(task) ?? Maybe<ClaudeWakeStep>.None,
                // Whether Open Claude on a task can open anything (task 6a57f59b): the line's Claude icon, its menu and its
                // thread offer Start Claude on this instead when its session cannot come back (a removed worktree).
                opensSession: task => claudeActions?.CanOpen(task) ?? true,
                // A start in flight (task ef2b68c9): the task's window and line leave Start Claude on this out until its
                // session is found, so a click in that gap cannot be taken for a second start.
                starting: task => claudeActions?.Starting(task) ?? false,
                // And, for the Inbox only, a start that went and has not begun its first turn yet (Deskbar task 517b54c2,
                // ClaudeSessions.AwaitsFirstTurn): the new task stays under Starting until it shows under Working now.
                freshStart: task => claudeSessions?.AwaitsFirstTurn(task) ?? false,
                // The Stop button (task e58a63c4): shown while a background session of the task is in a turn, and what it does.
                stopsClaude: task => claudeActions?.CanStopTurn(task) ?? false,
                stopClaude: task => claudeActions?.StopTurn(task) ?? Result.Failure(ClaudeActionsNotReady),
                // The mode line under a page's comment box and its menu (task 423db406, ClaudeTaskActions.ModeOf, SwitchMode).
                sessionModeOf: (task, session, fromTranscript) => claudeActions?.ModeOf(task, session, fromTranscript),
                switchMode: (task, session, mode) => claudeActions?.SwitchMode(task, session, mode) ?? Result.Failure(ClaudeActionsNotReady),
                // The model's pill at the row's other end (task 86347515, ClaudeTaskActions.ModelOf, SwitchModel).
                sessionModelOf: (task, session, fromTranscript) => claudeActions?.ModelOf(task, session, fromTranscript),
                switchModel: (task, session, model) => claudeActions?.SwitchModel(task, session, model) ?? Result.Failure(ClaudeActionsNotReady),
                // Working by its subagents alone (Deskbar task a4094a85): the page says "Claude's agents are working".
                throughAgents: task => claudeActions?.WorksThroughAgents(task) ?? false,
                // Idle, waiting on a command or a Monitor of its own (Deskbar task a4094a85): the page names the wait.
                waitsInBackground: task => claudeActions?.BackgroundWaitOf(task),
                // Start anyway and Hold on a line's menu (task baf83d68): the twins of `task start <id> --anyway` and
                // `task hold <id>`, each offered only where it would act.
                // Also on an open Unclaimed task (final review of PR 2, M12): a click-made task whose Start lost its claim
                // keeps the mark, and every later Start loses the same way, so the person's Start anyway is its way out.
                // Left out while Start's own claim is out (re-review R2): the claim's outcome is the start then.
                startsAnyway: task => (task.IsOpen && task.Unclaimed && !(claudeActions?.ClaimingNow(task.Id) ?? false))
                    || (claudeSessions?.WaitsToGo(task) ?? false),
                // The menu shows a refusal only; what went is the verb's reply, and the line itself shows it here.
                // byPerson: this is the person's own click, which may start an Unclaimed task without a claim
                // (ClaudeTaskActions.StartAnyway writes that on the task first); the pipe's twin may not.
                startAnyway: task => claudeActions is { } actions ? (Result)actions.StartAnyway(task, byPerson: true) : Result.Failure(ClaudeActionsNotReady),
                holds: task => claudeSessions?.CanHold(task) ?? false,
                hold: task => claudeActions?.Hold(task) ?? Result.Failure(ClaudeActionsNotReady),
                // "Hold until the limits are back" beside Hold (task baf83d68), the twin of `task hold <id> --until-limits`.
                holdsUntilLimits: task => claudeSessions?.CanHold(task, untilLimits: true) ?? false,
                holdUntilLimits: task => claudeActions?.Hold(task, untilLimits: true) ?? Result.Failure(ClaudeActionsNotReady),
                // End and End all sessions (Deskbar-reports #32), the twins of `task end-sessions <id> [<session>]`: how
                // many End all sessions would end (its menu item shows only above 0), and the act after the user's yes.
                endable: task => claudeActions?.Endable(task).Count ?? 0,
                endSessions: (task, session) => claudeActions?.EndSessions(task, session) ?? Result.Failure<int>(ClaudeActionsNotReady),
                // "Restart on" in both "⋯" menus (server-first placement PR 3b), the twin of `task restart <id> --on <where>`: the
                // machines the task's latest session can move to now, and the move. A session in a turn is not refused: the
                // move waits for the turn to end, as `task restart --after-turn` does (Deskbar task cb18e0a0).
                restartTargets: task => sessionMover?.Targets(task) ?? [],
                restartOn: (task, where) => sessionMover?.RestartAfterTurn(task, where, byUser: true) ?? Result.Failure<string>("Sessions can move to another machine only while the remote link runs."),
                // "Start on" in both "⋯" menus (server-first placement PR 4), the twins of
                // `task start <id> --on <where>`: the paired servers its list is made from.
                pairedServers: () => remoteLink?.Servers ?? [],
                // A session line's Compact and Clear (task 3cd6deba): /compact on that session, or a fresh session on the task.
                compactSession: (task, session) => claudeActions?.CompactSession(task, session) ?? Result.Failure(ClaudeActionsNotReady),
                // Clear starts a fresh session, so inside the usage reserve it asks first (task 7b445bda, App.ReserveAsk.cs),
                // once its own refusals have passed and before anything is stopped (askPastReserve). The pipe's
                // `task clear-session` does not ask: no one is at the desktop.
                clearSession: (task, session) => claudeActions?.ClearSession(task, session, askPastReserve: true) ?? Result.Failure(ClaudeActionsNotReady),
                // A session line's Phone in the task window (Deskbar task c1c2d155): Remote Control on, the link in the thread.
                remoteControlSession: (task, session) => claudeActions?.RemoteControlOn(task, session) ?? Result.Failure(ClaudeActionsNotReady),
                // A comment, an answer button and Reevaluate ask first inside the usage reserve too (task 7b445bda).
                goPastReserve: GoPastReserve,
                // Whether the new-task window offers "Add and start Claude" on its workspace (task 64c9eb8f's rule, as the
                // bar's add box asks it): sessions on, Claude Code installed, a folder to start in. No parent: the window
                // adds no subtasks.
                claudeStartsOn: workspace => claudeActions?.EnterStartsClaude(workspace, Maybe<Guid>.None) == true,
                // Where a session's transcript is (the Inbox page reads Claude's messages and steps from it, and the Terminal
                // tab draws it). A hosted session's is its mirrored copy (remote sessions step 6, TranscriptToRead).
                transcriptOf: session => claudeSessions?.TranscriptToRead(session) ?? Maybe<string>.None,
                // Whether there is a list to split the Claude working block by (task 10b49554): until the first one,
                // and while the feature is off, the block stays whole rather than showing every task idle.
                knowsActivity: () => claudeActions?.KnowsActivity ?? false,
                // Recurring tasks (task 0b78269e): a repeat's folder comes from the Start Claude folder pick, and "Wake now"
                // on a task between runs runs it (RecurringRunner.RunNow). Both read through their fields, built after this.
                pickFolder: (task, chosen) => claudeActions?.PickFolder(task, chosen),
                // "Wake now" is Petre's click, so its run starts uncapped (usage pacing step 3).
                // Inside the usage reserve it asks first (task 7b445bda), in TasksBoard.Wake before the run.
                runNow: id => recurringRunner?.RunNow(id, byUser: true) ?? Result.Failure("Deskbar is still starting up"),
                // Brought forward: raised, then activated (TasksBoard.Arrive). Activated through the activator, since a
                // `tasks-window show` typed in a terminal carries no foreground right. No move to the desktop in front
                // any more: the panel is pinned to every desktop (above).
                bringForward: hwnd => TasksBoard.Arrive(hwnd,
                    // Only on the desktop in front, which a pinned panel always is: a panel whose pin failed is left
                    // where it is rather than activated, which would take Petre to its desktop (Task 6 review, Minor 1).
                    onCurrentDesktop: () => OnDesktopInFront(hwnd),
                    // On top of its band before it is activated: activation alone left the floating window under others
                    // ("now it's behind somewhere", see TasksBoard.Arrive).
                    raise: () => TasksBoard.RaiseToTop(hwnd),
                    activate: () => tasksActivator.Activate(new WindowHandle(hwnd)),
                    trace: ClickTrace.Write))
            {
                // A task window (task dca4ebeb) opens on its task's workspace (Deskbar task 6fd73502), and Petre is taken
                // there with it; a task on no workspace comes to the desktop in front. One open elsewhere is moved first,
                // since activating it there would take Windows to that desktop; then it is raised and activated through
                // the activator, as the panel is (a `task open` typed in a terminal carries no foreground right). Each
                // window is an ordinary window, not pinned, so between opens it stays where Petre puts it.
                BringTaskWindowForward = BringTaskWindowHere,
                // The same without the activation or the switch, for TasksBoard.OpenWindow(activate: false) (an add box's
                // start from Deskbar task 2d3ccb8d until task bb7c200c): the window lands on top on its task's workspace
                // while the keyboard stays where it was.
                ShowTaskWindowHere = (hwnd, workspace) => BringTaskWindowHere(hwnd, workspace, activate: false),
                // A window reopened at start where it was left (Deskbar task de17bc89): moved to its workspace only, with
                // no switch or activation, so a start does not take the keyboard from where Petre is working.
                PutTaskWindowBack = (hwnd, workspace) => BringTaskWindowHere(hwnd, workspace, activate: false, raise: false),
                // The panel's N: the keyboard to the bar's "Add to deskbar…" box, as a click in it gives it; false when the
                // bar has no such box on show, and the panel opens the new-task window instead.
                TypeInBar = () => floatingBar?.TypeNewTask() ?? false,
                // A link in a task's text, once TasksBoard.OpenLink has gone to the task's workspace (Deskbar task 18f7e775):
                // a web link the browser would put in its window on another desktop, taking Petre there, opens in a new
                // browser window here instead (WorkspaceManager.OpenLinkHere has the measurement). The trace line says
                // which way each click went. Without workspaces, and when the start fails, the plain open as before.
                // A file link the click would open (FileLink.Plan) in a browser, a PDF or a page, goes the same way, with
                // the browser its type opens in (Deskbar task d0c4530a, FileAssociation has the measurement).
                OpenUri = uri =>
                {
                    var opened = manager is { } m
                        ? m.OpenLinkHere(new LinkHereOpen(uri, DefaultBrowser.Exe(), ProgramStarter.Start, IsBrowserAppWindow,
                            link => Result.Success().Tap(() => MarkdownBlocks.Open(link)),
                            FileOpensIn: link => FileLink.LocalPath(link)
                                .Where(path => FileLink.Plan(path, File.Exists, Directory.Exists).Action == FileLinkAction.Open)
                                .Bind(path => FileAssociation.OpenExeOf(Path.GetExtension(path)))))
                        : Result.Failure<string>("no workspaces");
                    ClickTrace.Write($"task link opened {uri.Host}{uri.AbsolutePath}: {(opened.IsSuccess ? opened.Value : "as usual, " + opened.Error)}");
                    if (opened.IsFailure) MarkdownBlocks.Open(uri);
                },
                // A web link's hover button (Deskbar task 05724df6): a new workspace named after the task, the task's
                // window moved in, and the link in a new window of the default browser there. The browser is started
                // the way a bookmark's link is when it needs a new window (BookmarkOpener.StartInNewWindow), and a PWA
                // window of the same browser is told apart by its AppUserModelID, as LinkWindowSource does.
                // A command's Run button (Deskbar task 5b367f87): the terminal on the task's workspace, the output back as
                // a reply when it ends (ClaudeTaskActions.RunCommand), and the button's hover text.
                RunCommandIn = (id, run) => claudeActions?.RunCommand(id, run)
                    ?? Result.Failure<IObservable<string>>(ClaudeActionsNotReady),
                // Empty for a run over SSH: before the actions are ready nothing says the session is on a server, and the
                // Run button's right-click offers that item only when this is not empty (task 3cd9ec44).
                DescribeRun = (id, run) => claudeActions?.DescribeRun(id, run)
                    ?? (run.OverSsh ? "" : $"Run in {Core.Tasks.CommandRun.NameOf(run.Shell)}, in a new terminal"),
                // "Open in a new workspace" on a task (Deskbar task fdbc8832): the throwaway workspace below the one in front,
                // grouped with it (WorkspaceManager.NewThrowawayBesideCurrent); the board then brings the task's page in.
                NewThrowawayWorkspace = title => manager is { } m
                    ? m.NewThrowawayBesideCurrent(title).Map(w => w.Id)
                    : Result.Failure<Guid>("Workspaces are not available in this mode."),
                // A task's own workspace (Deskbar task 683b662c, TasksBoard.OwnWorkspace.cs): the VS Code windows and their
                // titles, among which its sessions' own windows are found.
                EditorTitles = () => EditorTitles(),
                OpenInOwnWorkspace = (name, companion, uri) => manager is { } m
                    ? m.OpenLinkInNewWorkspace(new LinkWorkspaceOpen(name, companion, uri, DefaultBrowser.Exe(), ProgramStarter.Start,
                        IsBrowserAppWindow,
                        link => Result.Success().Tap(() => MarkdownBlocks.Open(link)))).Bind(_ => Result.Success())
                    : Result.Failure("Workspaces are not available in this mode."),
                // The workspace a task window sits on, saved with it so a start puts it back there (task de17bc89).
                WorkspaceOfWindow = hwnd => manager is { } m ? m.WorkspaceOf(new WindowHandle(hwnd)).Map(w => w.Id) : Maybe<Guid>.None,
                // A task window tiles like any app's window (task 4c746a42); on a workspace the tiler acts on, its place
                // is the grid's and is not saved as the place task windows open at. Asked of the workspace, not of the
                // board: a minimized or maximized tile is off the board while its normal rectangle is still the tile's,
                // and a restore or close then would save it. The same gate the Tiler is given in StartTiling.
                OnTiledWorkspace = hwnd => tiler is not null && manager is { } m
                    && m.WorkspaceOf(new WindowHandle(hwnd))
                        .Map(w => Core.Tiling.TilingGate.Acts(w, Core.Tiling.TilingGate.Allowed(Entitlement.Current.IsPro)))
                        .GetValueOrDefault(false),
                // The manager line's click (task 61e4d143): the Manager button's own, the manager's page (task 6c4c067f);
                // a refusal shows on the panel's problem line.
                OpenManager = OpenManagerPage,
                // The manager's page (task 6c4c067f): its box sends through ManagerActions.Send, its Claude button (task d04cf9f0) is the
                // button's old click (Open with its window), and its chat reads today's manager's transcript.
                SendToManager = (text, task) => ShownAssistant?.Send(text, task) ?? Result.Failure(NoAssistantShown),
                OpenManagerTerminal = () => ShownAssistant?.Open() ?? Result.Failure(NoAssistantShown),
                // The page's Compact and Clear (task 3cd6deba): /compact on today's manager, or a new manager in its place.
                CompactManager = () => ShownAssistant?.Compact() ?? Result.Failure(NoAssistantShown),
                ClearManager = () => ShownAssistant?.Clear() ?? Result.Failure(NoAssistantShown),
                // The page's Inspect (task 9a61011a): today's manager is woken with the task inspector's findings.
                InspectManager = () => ShownAssistant?.Inspect() ?? Result.Failure(NoAssistantShown),
                ManagerChat = ManagerChatSource,
                // The project assistants (App.Assistants.cs): the shown one's record for the page, and the project line's actions.
                ShownManager = () => ShownAssistantRecord,
                ShownPending = () => ShownAssistant?.PendingPosts ?? [],
                ShownName = () => shownAssistant.HasValue && manager.State.Projects.FirstOrDefault(p => p.Id == shownAssistant.Value) is { } shownProject
                    ? $"{shownProject.Name} assistant" : null,
                OpenAssistant = OpenAssistant,
                AskAssistant = AskAssistant,
                MergeLoop = MergeLoop,
                RunOnAssistant = RunOnAssistant,
                // The assistants by project, for the ones in windows of their own (Deskbar task 1aae707f).
                Assistants = SeamsForBoard(manager),
                // A task page whose session is on its way to a server says so, not that it ran there (Deskbar task 2c5aea16).
                // Read at each choice, since the mover is made with the remote link, after the board.
                // The restart's target, not SessionMover.Moving: that holds the task through a move AWAY from a server too, while
                // the session still names the server it leaves, and the page then said it was moving to that one (review).
                MoveTarget = taskId => hostedStarts?.ResumeTarget(taskId) ?? CSharpFunctionalExtensions.Maybe<Guid>.None,
                // And why it has not started there yet: the target's last refusal of the restart.
                MoveRefusal = taskId => hostedStarts?.ResumeRefusal(taskId) ?? CSharpFunctionalExtensions.Maybe<string>.None,
                // Allow / Deny from a task's page: the questions on show, as cards on the page and the Inbox's mark.
                Permissions = PermissionDesk,
                // A hosted session's copies are answered through the paired server (plan 2026-12-11-hosted-permission-cards).
                HostedQuestions = hostedQuestionMirror,
                // And what this PC runs for the paired client (task ee0bf0c4), drawn after the owner's lines. Set HERE, as the
                // board is made (Deskbar task d077ef48): the assignment beside RemoteHosting's wiring above runs before the board
                // exists, so the server's panel never drew its "RUNNING FOR" section. Read at each paint.
                HostedSessions = () => remoteHosting?.View ?? Core.Remote.HostedView.Empty,
                // A task window starting or stopping to glow (task 65ddc874): the bar draws its window rows again, since a
                // task change alone repaints only its task lines. Wired before RestoreWindows below, so reopened windows
                // on waiting tasks glow from the start. Posted, not run inline: the change can come from a task window's
                // activation, which a click on the bar's own icon sends synchronously, and a rebuild inside that click
                // would replace the row whose mouse-up is still bubbling (see MarkPressConsumed in FloatingBar).
                GlowingWindowsChanged = () => floatingBar?.Dispatcher.BeginInvoke(() => floatingBar?.RequestRebuild()),
            };

            // A panel left open at the last exit (AppState.TasksPanel, saved open by TasksBoard.Shutdown) opens again,
            // without being brought forward. The bar has shown by now, but the panel answers its strip notice on the
            // dispatcher, so this only marks it wanted and the panel docks once that answer runs (TasksPanel.Show).
            if ((manager.State.TasksPanel ?? TasksPanelState.Default).Open) tasksBoard.Restore();
            // The manager's docked panel (task 71aae045) the same way: handed to the board, and reopened when left open.
            tasksBoard.DockManager(managerWindow, managerPanel);
            // Not since step 2 of the project assistant design: which assistant was shown is not kept, so a restored page
            // would have nobody to send to (review finding). The page opens again from a project's line.
            // The task windows open at the last exit (AppState.OpenTaskWindows, Deskbar task de17bc89, "open tasks should
            // return to their places after deskbar is restarted") open again, each at its place and on its workspace,
            // without the keyboard. The Tiler, held since it started, is let go once they are back, so a tiled workspace
            // keeps the shape it had (Tiler's HELD AT START, Deskbar task 848f34a0).
            // The undocked assistants' windows (AppState.AssistantWindows, Deskbar task 1aae707f) come back the same way.
            ReleaseTilingAfterRestore(tasksBoard.RestoreWindows() + tasksBoard.RestoreAssistantWindows());

            hotkeys = new HotkeyService(direction => switcher.Step(direction), boundSwitcher,
                () => quickFind.Show(), boundQuickFind,
                // A key pressed where nothing is tiled, or with nothing that way, does nothing and says so only in the trace.
                direction => JumpToTile(direction).TapError(error => ClickTrace.Write($"tile jump {direction}: {error}")),
                boundTileJumps = WantedTileJumps());

            // Petre: "i want it configurable". Rebinding is driven off StateChanged rather
            // than off a callback from the Shortcuts tab, so ANY route that changes the
            // shortcut takes effect immediately -- the editor today, and anything else that
            // ends up writing it later. Comparing against what is currently bound makes this
            // a no-op on the many pulses that have nothing to do with shortcuts.
            manager.StateChanged.Subscribe(_ => RebindSwitcherIfChanged());
            manager.StateChanged.Subscribe(_ => RebindQuickFindIfChanged());
            // Posted, unlike the two above. They change only from Settings, on this thread; this one follows the
            // workspaces, and StateChanged comes on a thread of Windows' own when a desktop is closed in Task View. A
            // hotkey is freed only by the thread that took it. It also keeps the message box out of the change itself.
            manager.StateChanged.Subscribe(_ => Dispatcher.InvokeAsync(RebindTileJumpsIfChanged));
            // At most one failure per chord, each naming its chord, since the whole point is that
            // the reader can go and change it on Settings -> Shortcuts.
            if (hotkeys.Failures.Count > 0)
                MessageBox.Show(
                    string.Join("\n", hotkeys.Failures)
                    + "\n\nDeskbar will keep running. Pick a different chord on Settings → Shortcuts.",
                    "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // Safety-net sweep (spec §5): event-driven handling is the fast path, this is the
        // truth. Every 5s it re-asserts drifted titles, adopts persisted renames, and --
        // added after Petre found two windows missing from his Personal row -- reconciles the
        // window list itself against what the OS actually lists.
        //
        // That second job matters because WinEvents are lossy in two different ways: an
        // OUTOFCONTEXT event can be dropped when the message queue is busy, and a HIDE that
        // did not mean "gone" leaves a window flagged hidden until a SHOW that a window on
        // another virtual desktop never fires. Either way the bar silently loses a window
        // forever. See WindowMonitor.Resync for the full account. Costs one EnumWindows per
        // tick in the steady state.
        if (!compatibilityMode)
        {
            var sweep = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            var sweeps = 0;
            sweep.Tick += (_, _) =>
            {
                // ISOLATED, and traced, as a GUARD rather than as a fix for anything observed. Worth
                // being clear about that, because it was written while chasing a bug that turned out to
                // be elsewhere (a tray-minimised window has no resolvable desktop; see
                // WorkspaceManager.lastKnownDesktop) and a comment claiming otherwise would be a false
                // record.
                //
                // The reasoning stands on its own. This sweep is the app's only repair mechanism for a
                // window list that WinEvents can only ever lose entries from. An exception in a
                // DispatcherTimer tick goes to the dispatcher's unhandled handler, which this app
                // deliberately swallows so a stray fault cannot take the process down with renamed
                // titles still applied. The cost of that mercy would be a sweep that throws once and
                // then throws forever, silently, freezing the window list at that moment -- and the
                // reads inside it (a process path, a command line) are exactly the ones that throw for
                // an elevated or exiting process.
                //
                // So each job runs on its own and each failure is written down once. If the trace ever
                // shows one of these lines, that is a real bug with a name, found before it could look
                // like something else.
                try { monitor.Resync(); }
                catch (Exception e) { ClickTrace.Write($"sweep: Resync threw {e.GetType().Name}: {e.Message}"); }

                // ...and then the same question of the MANAGER's list, which used to reconcile against
                // nothing. Petre: "i also don't see obs in the notary workspace", with the bar still
                // drawing a row for a handle Windows had destroyed.
                //
                // The line above repairs the monitor's list, and its adopt half skips anything the
                // monitor already knows -- so a window that reached the monitor but not the manager was
                // invisible until the app was restarted. Immediately after Resync, so an adoption the
                // monitor has just made is offered onward in the same tick rather than five seconds
                // later.
                try { manager.RepairWindowList(); }
                catch (Exception e) { ClickTrace.Write($"sweep: RepairWindowList threw {e.GetType().Name}: {e.Message}"); }

                try { manager.ReapplyRenames(); }
                catch (Exception e) { ClickTrace.Write($"sweep: ReapplyRenames threw {e.GetType().Name}: {e.Message}"); }

                // Where each open folder is sitting (#132). Rides this timer rather than owning one
                // because it asks the same question the sweep already exists to ask -- where windows
                // ARE -- and because a position has to survive two ticks to be believed, which makes
                // the sweep's own interval the unit of patience. Writes only when an answer changes,
                // so the steady state is one dictionary lookup per window with a folder open.
                try { manager.SnapshotContainerHomes(); }
                catch (Exception e) { ClickTrace.Write($"sweep: SnapshotContainerHomes threw {e.GetType().Name}: {e.Message}"); }

                // A heartbeat, rare enough to be free: one line on the first tick and one every five
                // minutes after. A stalled timer is otherwise indistinguishable from a timer whose
                // work does nothing, and telling those apart is what cost this afternoon.
                if (++sweeps == 1 || sweeps % 60 == 0) ClickTrace.Write($"sweep tick {sweeps}");
            };
            sweep.Start();
        }

        // Time tracking's own clock (#53). A THIRD timer rather than a job on the 5s sweep, and
        // the interval is the reason: accrual credits whatever the interval is, so riding the
        // sweep would mean crediting five seconds at a time, twelve times more writes to the
        // ledger for no more accuracy. Fifteen seconds is the granularity Petre's own proposal
        // asked for, and it is also the error bar on a switch mid-tick -- which is not worth more
        // precision than that.
        //
        // Started even in compatibility mode: there are still workspaces to attribute time to,
        // and the only thing missing there is the ability to MOVE windows between them.
        timeTracker.Start();
        // Two years of history is generous for a personal tool and still trivially small; the
        // point is only that "forever" is not a plan. Pruned once, at startup, because a
        // background prune is machinery for a problem measured in kilobytes per year.
        timeTracker.Forget(DateOnly.FromDateTime(DateTime.Now).AddYears(-2));

        var tracking = new System.Windows.Threading.DispatcherTimer { Interval = ActivityAccrual.TickInterval };
        tracking.Tick += (_, _) => timeTracker.Tick(manager.CurrentWorkspaceId, ActivityAccrual.TickInterval);
        tracking.Start();
        // Whatever is still unwritten when the app closes. Exiting is the one moment a lost five
        // minutes is guaranteed rather than merely possible.
        Exit += (_, _) => timeTracker.Flush();
        // Every save made on the way out (the tasks panel's open state, the time tracker's last state) is queued by
        // now: Exit is the last event the app raises. Disposing flushes them and writes any later one synchronously.
        Exit += (_, _) => saves?.Dispose();

        // The "Restore workspaces?" prompt USED to appear here. Petre: "this seems like an
        // overkill", then "no, bad, don't want this". Gating it to first-run-after-reboot was
        // my first answer and it was the wrong one -- he did not want a better-timed prompt, he
        // did not want the prompt.
        //
        // Removing it left the whole LAUNCH path unreachable, because Settings' Windows tab (the
        // other ▶ Start surface) had already gone: StartWorkspace, StartRosterEntry,
        // RegisterPendingLaunch, PendingPlacements, IAppLauncher and AppLauncher are all deleted
        // with it, and placement precedence drops from three tiers to two.
        //
        // The ROSTER itself stays and is untouched. It is the workspace half of placement
        // memory (identity -> workspace, written on every Place), which is what puts a window
        // back where you last had it. Only the ability to relaunch a closed app is gone.

        // OS shutdown/logoff: every window is about to close, and each close would fire
        // Disappeared and ERASE the inventory placement memory needs. Unhook the monitor
        // FIRST so state.json keeps its last-known contents, then put titles back.
        //
        // Fix round 1 (reviewer, minor): deliberately does NOT call hotkeys?.Dispose()
        // here, unlike ExitApp() below. SessionEnding means Windows is tearing the whole
        // process down for logoff/shutdown regardless of what we do -- RegisterHotKey's
        // registrations are per-process and vanish with it, so unregistering first would
        // be pure ceremony with nothing left to observe the result. ExitApp is the
        // orderly, still-running-normally exit path (tray menu -> Exit), where disposing
        // first is the tidy, deterministic thing to do. The asymmetry is intentional.
        SessionEnding += (_, _) =>
        {
            // The grid stands down too: windows closing for the logoff must not make the rest re-tile. Nulled
            // as ExitApp does, so a licence refresh that lands after this (RefreshEntitlement posts its Refresh
            // through the dispatcher) finds no Tiler to poke.
            tiler?.Dispose();
            tiler = null;
            tileSurface?.Dispose();
            tileSurface = null;
            monitor.Dispose();
            manager.RestoreAllTitles();
            // Sign-out puts Windows' taskbar flashing back too, so a session that starts without Deskbar (start
            // with Windows unticked) has its flash. With Deskbar starting at sign-in it takes hold again there.
            // The watch goes first, so its poll cannot take hold again behind this.
            quietTaskbarWatch?.Dispose();
            TaskbarFlashingSwitch.Sync(false);
            classNameSlots?.Dispose();
            // No more `claude` polls or resumes once the session is ending; running Claude sessions are not touched.
            DisposeAssistants();
            usageInvestigations?.Dispose();
            memoryInvestigations?.Dispose(); lowMemory?.Dispose();
            claudeActions?.Dispose();
            commentWaker?.Dispose();
            // Every permission question released: its hook script ends printing nothing, and the terminal asks.
            permissionKeeper?.Dispose();
            promptSettle?.Dispose();
            orphanSweep?.Dispose();
            pullRequestWatch?.Dispose();
            runningChangeWatch?.Dispose();
            deployRecipeWatch?.Dispose();
            ciNewsHeard?.Dispose();
            ciNews?.Dispose();
            repoWatchPoll?.Dispose();
            issueWatchPoll?.Dispose();
            claudeInbox?.Dispose();
            peopleNamer?.Dispose();
            taskIssueWriter?.Dispose();
            ownWorkspaceWatch?.Dispose();
            pullRequestButtons?.Dispose();
            worktreeCleanup?.Dispose();
            claudeSessions?.Dispose();
            // The tasks panel, before WPF's Shutdown closes its window (which follows this event when nothing cancels
            // it): saved open if it was, so it opens again at the next sign-in, and its strip given back. Without
            // this, that close reads as the user's Alt+F4 and saves it closed (TasksBoard.Shutdown).
            tasksBoard?.Shutdown();
            managerDock?.Shutdown();
            // Windows may end the process soon after this returns, so the queued saves (the panel's state just above
            // among them) go to the disk now rather than in the Exit event, which a sign-out may never reach.
            if (saves?.Flush(TimeSpan.FromSeconds(5)) == false) ClickTrace.Write("sign-out: a save was still waiting after 5 s");
        };

        // WINDOW CLASS NAMES STAY AVAILABLE ON EVERY PROCESSOR (task c5e9b17f; ClassNameSlots has what was measured).
        // Program.RunApp balanced the slots once before the first window. They drift again, because a name is taken on
        // the processor that registers it and returned on the one that releases it, so the same balance runs every
        // ClassNameSlots.KeepEvery and soon after any refused window, on a thread of its own. It is what keeps the next
        // tooltip, menu or ring frame from being refused, here and in every other program of the session. Traced only
        // when the outcome changes: one line on the first look, then silence for as long as nothing is short.
        classNameSlots = ClassNameSlots.Keep(outcome =>
        {
            var line = outcome.IsSuccess ? outcome.Value.ToString() : outcome.Error;
            if (line == classNameSlotsSaid) return;
            classNameSlotsSaid = line;
            ClickTrace.Write($"class names: {line}");
        });

        // The start is over once the dispatcher has nothing left to do: OnStartup queues work (the bar's first build,
        // the strips, the tasks panel) that runs after it returns, and a window refused there is still a failed start.
        // ApplicationIdle runs after all of that. From here on the dispatcher handler lives through a refused window
        // instead of starting the next copy (task c1e6c1ae).
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () => startupFinished = true);
    }

    // The Store copy's first start takes autostart over from the direct build: it deletes the Run value
    // `Deskbar` and the Start menu's Deskbar.lnk, once, behind a marker file in the state folder, and never
    // under DESKBAR_APPDATA. Its own autostart is the package's startup task, and leaving the direct build's
    // would start a second bar at login. PackagedTakeover has every rule; the plan is empty outside the
    // package (IsPackaged below, Store packaging design:
    // docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md), so this is a no-op for the direct
    // build.
    //
    // Called from OnStartup only once the state has loaded, after both RefuseNewerState early returns. A copy
    // that refuses a state.json written by a newer major version shows its dialog and exits; if it had taken
    // autostart over first, it would have deleted the other (newer, working) copy's autostart on its way out
    // and left the machine with no bar at the next sign-in. Its order against StartMenuShortcut.Ensure does
    // not matter: Ensure is a no-op under the package (RunsAsPublished is false there), and the plan is empty
    // outside it.
    static void TakeOverAutostartIfPackaged()
    {
        var takeoverFacts = new TakeoverFacts(
            Packaged: PackageIdentity.IsPackaged,
            MarkerExists: File.Exists(Path.Combine(AppPaths.NewStateDir, PackagedTakeover.MarkerName)),
            RootOverridden: AppPaths.RootOverridden,
            DirectRunValueExists: StartupRegistration.IsEnabled,
            DirectShortcutExists: File.Exists(StartMenuShortcut.ShortcutPath),
            DirectProtocolExists: TaskLinkProtocol.DirectKeyExists);
        PackagedTakeoverApplier.Apply(PackagedTakeover.Plan(takeoverFacts), AppPaths.NewStateDir, ClickTrace.Write);
    }

    // A state.json stamped by a newer MAJOR version (the Store build lags the GitHub one and both share the
    // file; see docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md) is not corrupt. Backing it up and
    // starting clean, or starting empty, would let a later Save overwrite the newer copy's settings. So show
    // the message and exit, leaving the file exactly as it is. Returns true when it did, and the caller must
    // then return from OnStartup. Safe early in startup: no Exit handler is registered yet (the first is
    // added further down), and App.xaml uses ShutdownMode=OnExplicitShutdown, so nothing else keeps it alive.
    bool RefuseNewerState(string loadError)
    {
        if (!StateVersionGate.IsRefusal(loadError)) return false;
        MessageBox.Show(loadError, "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning);
        Shutdown();
        return true;
    }

    // Finding 1 (reviewer, Critical): renames (never deletes) a corrupt state.json so the
    // user's data stays recoverable, and tells them about it. Called once, right before
    // the retried manager.Start() -- by the time this returns, nothing has had a chance to
    // persist an empty state over the original file.
    // A FIRST INSTALL'S SETUP. Petre, asked whether "start with Windows" is on after an install (only for the Store
    // build, whose startup task the manifest enables) and then "also, add multiple workspaces the first time it's
    // installed": start with Windows on, and three workspaces, Work, Personal and Projects, the desktops already
    // there kept and named first (WorkspaceManager.SeedFirstWorkspaces).
    //
    // Only for a PUBLISHED build run against the real profile. A development build started with a scratch profile
    // (DESKBAR_APPDATA) also finds no state.json, and would otherwise name or create desktops on the real machine and
    // point the login entry at a bin folder, the very thing StartupRegistration.ReassertIfEnabled already refuses.
    //
    // Start with Windows: the Run value for the direct build. The Store copy leaves it alone: its startup task is
    // already enabled by its manifest, and the Store packaging design keeps the Run value out of the package
    // (docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md).
    static readonly IReadOnlyList<string> FirstWorkspaces = ["Work", "Personal", "Projects"];

    static void SetUpFirstInstall(WorkspaceManager manager)
    {
        if (!StartupRegistration.RunsAsPublished || AppPaths.RootOverridden)
        {
            ClickTrace.Write("first install: not a published build on the real profile, nothing set up");
            return;
        }
        manager.SeedFirstWorkspaces(FirstWorkspaces);
        if (!PackageIdentity.IsPackaged)
            StartupRegistration.Enable()
                .Tap(() => ClickTrace.Write("first install: start with Windows turned on"))
                .TapError(e => ClickTrace.Write($"first install: start with Windows not turned on: {e}"));
    }

    static void BackupCorruptState(string statePath, string loadError)
    {
        try
        {
            if (File.Exists(statePath))
            {
                var backupPath = statePath + ".bak";
                // Don't clobber a previous backup's forensic value -- an already-backed-up
                // corruption episode gets its own timestamped name instead.
                if (File.Exists(backupPath))
                    backupPath = $"{statePath}.{DateTime.Now:yyyyMMddHHmmss}.bak";
                File.Move(statePath, backupPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: even if the rename itself fails (e.g. file locked by another
            // process), the MessageBox below still fires -- the user is never left thinking
            // everything is fine when it isn't.
        }

        MessageBox.Show(
            $"Deskbar found a corrupted state file and could not load your saved workspaces:\n{loadError}\n\n" +
            "The corrupted file was backed up (state.json.bak) rather than deleted. Starting fresh.",
            "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // SINGLE INSTANCE, which matters now that a left-click opens this: the old version built
    // a new ManageWindow on every call, which was tolerable behind a menu item and would
    // stack up a pile of identical windows behind an easily-mis-clicked tray icon. A second
    // click now surfaces the window that is already open instead.
    void OpenManage()
    {
        if (manageWindow is { IsVisible: true })
        {
            if (manageWindow.WindowState == WindowState.Minimized) manageWindow.WindowState = WindowState.Normal;
            manageWindow.Activate();
            return;
        }

        // The Deskbar Pro tab's buttons (ManageWindow.Pro.cs): the bar's own Get Pro (which buys in the Store copy), the
        // Store page directly for the GitHub copy (the tab has already explained, so no dialog first), Report a
        // problem…, an immediate licence read, and the add-on's price in the user's currency (asked only when packaged).
        manageWindow = new ManageWindow(manager!, compatibilityMode, timeTracker, pro: new ManageWindow.ProActions(
            GetPro, OpenStoreForPro, ReportProblem, RefreshEntitlementAsync,
            () => Deskbar.Windows.Store.StorePrice.ProPriceAsync(barHandle)),
            // Ruling 20: why Claude Code's list of sessions cannot be read, under the resume box.
            claudeListProblem: claudeSessions?.ListProblem,
            // Task eb28fb28: the tools Deskbar's sessions need, found or missing, and the button that installs the missing.
            tools: new ManageWindow.ToolActions(
                Deskbar.Windows.Claude.ToolLocator.Missing,
                () => claudeActions?.InstallTools() ?? Result.Failure("Claude sessions are not ready yet. Try again in a moment.")),
            // The Servers tab (server-first placement PR 4) pairs, shows and sets up the remote link, the overflow line and
            // where each repo's sessions run.
            remote: remoteLink,
            // Its "This PC now": the bar's shared readings, and this PC's load against the overflow line.
            stats: systemStats,
            placementLoad: () => claudeSessions?.PlacementLoad() ?? Core.Remote.ThisPcLoad.Unknown,
            // The task issue switches' effective state, from what the writer has learned (ManageWindow.TaskIssues.cs).
            taskIssues: taskIssueWriter,
            // The GitHub tab's "Make this PC the main one" (App.MainPc.cs, Deskbar task 8875a256).
            makeMainPc: () => MakeThisPcMain(manager!),
            // The restart a newly chosen theme needs (Theme.cs): the menus' own Restart Deskbar.
            restart: RestartApp);
        manageWindow.Closed += (_, _) => manageWindow = null;
        manageWindow.Show();
    }


    // Task 11 fix round 4 (Petre: the bar stayed behind on workspace switch): dogfooding
    // our own Pin support. The FloatingBar is an ordinary top-level window --
    // without pinning, each belongs to whichever desktop it happened to be showing on
    // and vanishes the instant Petre switches away, defeating the entire point of an
    // "always visible" bar / "peek from anywhere" panel. Pinning makes them omnipresent.
    //
    // The caller passes the handle it already created with EnsureHandle(), so there is no
    // "is it shown yet" question left to guard. Guarded by the pinned flag so the native
    // pin call (and, on failure, the MessageBox) happens at most ONCE per window lifetime:
    // Windows' pin state lives on the hwnd and survives Hide()/Show() cycles, and this
    // window is never closed or recreated while the app runs.
    //
    // Pinning our own window used to be invisible to the rest of the app because
    // WindowMonitor hooked with WINEVENT_SKIPOWNPROCESS. That flag is gone (Petre wanted to
    // see the Settings window in the bar), so the bar would now be a perfectly ordinary
    // pinned window as far as the overview is concerned -- which is exactly why the caller
    // registers this handle with monitor.Ignore first.
    // ORDER IS LOAD-BEARING, and this is the second time this file has had to learn it. Petre, with a
    // screenshot: "TaskSpaces could not pin the floating bar to every workspace: Unexpected error
    // pinning window 13375486: Element not found. (0x8002802B)".
    //
    // That came from moving this call to before the bar's first Show(), on the reasoning written
    // below that a real handle is all it needs. A handle is NOT all it needs: pinning is a statement
    // about which desktops a window appears on, and a window that has never been shown is on no
    // desktop at all -- the same TYPE_E_ELEMENTNOTFOUND the virtual-desktop API returns for any
    // window it cannot place. So the pin now follows the Show, every time, and the flag below keeps
    // it to once.
    void PinFloatingBar(nint hwnd)
    {
        if (floatingBarPinned) return;
        floatingBarPinned = true;
        desktops!.Pin(new WindowHandle(hwnd))
            .TapError(err => MessageBox.Show(
                $"Deskbar could not pin the floating bar to every workspace:\n{err}\n\nIt will only stay visible on the desktop it was shown on.",
                "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning));
    }

    // PINNED AFTER ITS FIRST SHOW, AND TRIED AGAIN UNTIL IT TAKES (task b62c4472): the tasks panel, the manager's docked
    // panel and the manager dock's placeholder. Pinned once, since a pin lives on the hwnd and survives Hide()/Show() (see
    // PinFloatingBar below). Not inside IsVisibleChanged, which fires in the middle of the panel's own dock, and the pin is
    // a COM call that pumps messages, so it is queued.
    //
    // A pin straight after the show failed on every start (the trace: "tasks panel pin failed" and "manager panel pin
    // failed: ... Element not found. (0x8002802B)" a few ms after each first show), because the shell places a newly shown
    // window on a desktop only a moment later, and before that the window is on no desktop to pin from. It used to be
    // tried again only on the next show, so the panel stayed on one desktop meanwhile, and the arrival's "is it on the
    // desktop in front?" said no (TasksBoard.Arrival.cs). Now a failure is tried again ShownPinRetry later, ShownPinTries
    // times in all, and only then left to the next show. A window hidden meanwhile stops the tries (it is on no desktop
    // again), and its next show starts them afresh.
    const int ShownPinTries = 10;
    static readonly TimeSpan ShownPinRetry = TimeSpan.FromMilliseconds(250);

    void PinWhenShown(Window window, nint hwnd, string name)
    {
        var pinned = false;
        var trying = false;

        void Try(int triesLeft)
        {
            if (!window.IsVisible)
            {
                trying = false;
                return;
            }
            var result = desktops!.Pin(new WindowHandle(hwnd));
            if (result.IsSuccess)
            {
                pinned = true;
                trying = false;
                // One line when it took a retry, so the trace shows how long the shell took to place the window.
                if (triesLeft < ShownPinTries) ClickTrace.Write($"{name}: pinned on try {ShownPinTries - triesLeft + 1}");
                return;
            }
            if (triesLeft <= 1)
            {
                trying = false;
                ClickTrace.Write($"{name} pin failed: {result.Error}; tried {ShownPinTries} times, the next show tries again");
                return;
            }
            var again = new System.Windows.Threading.DispatcherTimer { Interval = ShownPinRetry };
            again.Tick += (_, _) =>
            {
                again.Stop();
                Try(triesLeft - 1);
            };
            again.Start();
        }

        window.IsVisibleChanged += (_, _) =>
        {
            if (!window.IsVisible || pinned || trying) return;
            trying = true;
            _ = Dispatcher.InvokeAsync(() => Try(ShownPinTries));
        };
    }

    // --- the screen strips -------------------------------------------------------------------------------
    //
    // One strip for one screen, as the strip set creates it (ScreenStrips' `create`). Its right-click opens the bar's
    // own menu and an icon dropped on it lands on its screen (FloatingBar.Strips.cs); both are init-only on the strip,
    // so they are wired here, at birth. The drop names the strip itself, which a lambda in the strip's own initializer
    // cannot capture, hence the declaration first. Presses need nothing here: the bar wires them on its first fill.
    ScreenStrip NewScreenStrip(MonitorBounds screen)
    {
        ScreenStrip? strip = null;
        strip = new ScreenStrip(screen)
        {
            MenuRequested = () => floatingBar?.OpenStripMenu(strip!),
            Dropped = window => floatingBar?.DropOnStrip(strip!, window),
        };
        return strip;
    }

    // --- the detached stats window ----------------------------------------------------------------------
    //
    // The bar's stats line, pulled out into a small always-on-top window (DetachedStatsWindow). App owns it for the
    // reasons it owns the bar's hwnd work: the window has to be registered with Ignore and pinned across desktops,
    // and neither is the window's business. While it is shown, the bar hides its own line (AppState.DetachedStats).

    // Where the window opens the first time, before it has ever been placed: the top right of the main screen, clear
    // of the bar's usual corner. Shared by the stats line's menu item and `stats detach`.
    static DetachedStatsState FirstDetachedStatsPlace() => new(true, SystemParameters.WorkArea.Right - 300, 12);

    // Shows the window at `at`, creating it the first time, and records that it is up.
    void ShowDetachedStats(DetachedStatsState at)
    {
        if (detachedStats is null)
        {
            detachedStats = new DetachedStatsWindow(manager!, systemStats!, () => floatingBar?.OpenTaskManager());
            // Ignore BEFORE the first Show, as for the bar: WindowMonitor does not skip our own process, and a
            // window shown first would list itself in the bar.
            monitor!.Ignore(detachedStats.EnsureHandle());
            detachedStats.ReturnRequested += ReturnStats;
        }

        detachedStats.ShowAt(at);

        // Pinned to every desktop once, and AFTER the first Show, like the bar (see PinFloatingBar): a window that
        // has never been shown is on no desktop and cannot be pinned. A failure is traced, not shown: the window
        // still works, it just stays on the desktop it was opened on.
        if (!detachedStatsPinned)
        {
            detachedStatsPinned = true;
            desktops!.Pin(new WindowHandle(detachedStats.EnsureHandle()))
                .TapError(err => ClickTrace.Write($"detached stats pin failed: {err}"));
        }

        manager!.SaveDetachedStats(at with { Shown = true });
    }

    // "Put stats back on the bar": the window goes and the bar's own line returns on the state pulse this sends.
    // The position stays in the state, for the next detach.
    void ReturnStats()
    {
        if (detachedStats is not { } window) return;
        window.Hide();
        manager!.SaveDetachedStats((manager.State.DetachedStats ?? new DetachedStatsState(false, window.Left, window.Top)) with { Shown = false });
    }

    // --- minimizing the bar to a taskbar button (#173) --------------------------------------
    //
    // Petre: "i want ability to minimize the floating bar, which gets minimized in every workspace
    // as an item in the taskbar."
    //
    // The second half of that sentence is the whole design. Windows gives a taskbar button only to
    // windows on the CURRENT desktop, so a stand-in that was not pinned would leave a button on the
    // desktop he minimized from and nothing anywhere else -- and the bar he had just put away is
    // the surface he uses to move between desktops in the first place. BarStandIn carries the rest
    // of the reasoning, including why the bar cannot simply minimize itself.

    // Show, then pin: see PinFloatingBar. Used by startup and by every restore, so a bar that
    // started minimized is pinned the first time it is actually on screen rather than never.
    void ShowBarAndPin()
    {
        floatingBar!.ShowBar();
        PinFloatingBar(barHandle);
    }

    // Turns a packaged program's old Program bookmark (exe in one version's WindowsApps folder, plus whatever command
    // line its window was started with) into the App bookmark the window's menu makes now (Deskbar task e7fb8e04:
    // the Teams chip replayed "msteams:system-initiated" and Teams stayed in the tray). The families are collected
    // here, looked up through the package manager on a pool thread, and the answers applied back on this thread,
    // which owns the manager. A start with no such bookmark does nothing at all; a lookup that fails leaves the
    // bookmark as it was, to be tried again at the next start. Inside the Store package the lookup may need the
    // packageQuery capability, which the package does not declare; there it fails into "no answer" and heals nothing,
    // which is harmless (the window's menu still makes App bookmarks).
    void HealPackagedBookmarks(WorkspaceManager manager)
    {
        var families = manager.State.Workspaces.SelectMany(w => w.Bookmarks)
            .Select(Core.Bookmarks.BookmarkCandidates.PackageToHeal).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (families.Count == 0) return;
        var sources = new Windows.Shell.ShellBookmarkSources();
        Task.Run(() => families.ToDictionary(f => f, sources.AppIdOfPackage, StringComparer.OrdinalIgnoreCase))
            .ContinueWith(done =>
            {
                if (!done.IsCompletedSuccessfully) return;
                var ids = done.Result;
                Dispatcher.BeginInvoke(() =>
                {
                    ClickTrace.Write($"bookmarks: healing packaged programs {string.Join(", ", ids.Select(p => $"{p.Key} -> {p.Value ?? "none"}"))}");
                    manager.HealBookmarks(b => Core.Bookmarks.BookmarkCandidates.Healed(b, f => ids.GetValueOrDefault(f)));
                });
            }, TaskScheduler.Default);
    }

    // The user gesture: the button on the bar, "Minimize bar" on either of the bar's own menus, or
    // the tray item. Guarded on standIn, because three entry points can reach it.
    void MinimizeBar()
    {
        if (floatingBar is not { } bar || standIn is not null) return;
        bar.MinimizeToTaskbar();
        ShowStandIn();
    }

    // Startup into the state the last session was left in. Split from MinimizeBar because the bar
    // must NOT persist here: see FloatingBar.AdoptMinimizedState.
    void StartMinimized()
    {
        floatingBar!.AdoptMinimizedState();
        ShowStandIn();
    }

    void ShowStandIn()
    {
        var window = new BarStandIn { Icon = AppIcon };
        standIn = window;
        window.RestoreRequested += RestoreBar;

        // Ignore BEFORE Show, exactly as the bar does: WindowMonitor does not skip our own process,
        // so an EVENT_OBJECT_SHOW that arrived first would give the stand-in a permanent row in the
        // bar it is standing in for -- and since it is pinned, that row would be the pinned one.
        var hwnd = window.EnsureHandle();
        monitor!.Ignore(hwnd);

        // Shown NORMAL first, off the virtual screen, and minimized only after the pin. Same lesson
        // as PinFloatingBar above, one step further: a window has to be on a desktop before it can
        // be pinned to all of them. Nothing flashes, because "normal" here is a 320x120 window
        // parked at -32000 with ShowActivated false.
        window.Show();

        // What puts the button on every workspace. Failure is REPORTED AND SURVIVED rather than
        // thrown: on a Windows build whose desktop COM we cannot drive, the button still exists on
        // this desktop and the tray's "Show bar" is still there on all of them.
        desktops!.Pin(new WindowHandle(hwnd))
            .TapError(err => ClickTrace.Write($"bar standin pin failed: {err}"));
        var pinnedAfterPin = desktops.IsPinned(new WindowHandle(hwnd)).GetValueOrDefault(false);

        window.MinimizeToButton();

        // BOTH readings, because both were doubted and only one can be checked by looking. A pinned
        // window still reports the desktop it was BORN on through the public
        // IVirtualDesktopManager::GetWindowDesktopId -- the bar, pinned for months and visible on
        // every desktop, reports one too -- so an external probe cannot tell pinned from unpinned and
        // this line is the only honest record. The second reading answers the other question that
        // shape raised: minimizing does not undo the pin.
        ClickTrace.Write($"bar standin pinned={pinnedAfterPin} then after minimize=" +
                         desktops.IsPinned(new WindowHandle(hwnd)).GetValueOrDefault(false));

        RefreshTrayMenu();
    }

    // Every way back: the taskbar button, the X on its thumbnail, Alt+Tab, and the tray item.
    void RestoreBar()
    {
        if (standIn is { } window)
        {
            standIn = null; // before Close, so the Closing this may raise finds nothing to restore
            window.RestoreRequested -= RestoreBar;
            if (!window.IsClosing) window.Close();
        }

        if (floatingBar is not null) ShowBarAndPin();
        // It has been off screen while other windows held the foreground, and topmost is a band
        // rather than a rank, so without this it comes back underneath whatever climbed over it.
        floatingBar?.ReclaimTopmost();
        RefreshTrayMenu();
    }

    // One place that builds the tray menu, so the update item and the bar item cannot knock each
    // other out: before this the only rebuild was Announce's, which passed the update and nothing
    // else, and would now have dropped the bar toggle every time a release was found.
    void RefreshTrayMenu()
    {
        if (trayIcon is null) return;
        trayIcon.ContextMenu = TrayMenu.Build(compatibilityMode, OpenManage, ExitApp, CheckForUpdateNow,
            pendingUpdate, BarToggle(), ReportProblem, RestartApp, TestBuildMenu(), claudeAccounts);
    }

    (string Label, Action Toggle)? BarToggle() =>
        floatingBar is not { } bar ? null
        : bar.Minimized ? ("Show bar", (Action)RestoreBar)
        : ("Minimize bar", MinimizeBar);

    // Re-registers the Alt+Tab-style switcher when its configured chord changes, and moves
    // the picker's hold-detection onto the new modifiers at the same time. Both halves must
    // move together: a chord registered on Win+Tab whose release poll still watched Ctrl+Alt
    // would open the picker and never close it.
    void RebindSwitcherIfChanged()
    {
        var configured = Chord.Parse(manager!.SwitcherShortcut);
        if (configured.IsFailure || configured.Value == boundSwitcher) return;
        boundSwitcher = configured.Value;
        switcher!.Rebind(boundSwitcher);
        // A chord another app already owns is worth saying out loud: this is a change Petre
        // just made by hand, so silence would read as "applied" when nothing was.
        hotkeys!.BindSwitcher(boundSwitcher)
            .TapError(err => MessageBox.Show(err, "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning));
    }

    // The same for quick find's chord, off the same StateChanged pulse.
    void RebindQuickFindIfChanged()
    {
        var configured = Chord.Parse(manager!.QuickFindShortcut);
        if (configured.IsFailure || configured.Value == boundQuickFind) return;
        boundQuickFind = configured.Value;
        hotkeys!.BindQuickFind(boundQuickFind)
            .TapError(err => MessageBox.Show(err, "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning));
    }

    // And for the tile jumps, whose chords are also let go when the last tiled workspace is untiled and taken again when
    // one is tiled (HotkeyService.BindTileJumps). A ValueList compares by contents, so every other pulse is a no-op.
    void RebindTileJumpsIfChanged()
    {
        if (hotkeys is null) return;
        var wanted = WantedTileJumps();
        if (wanted.Equals(boundTileJumps)) return;
        boundTileJumps = wanted;
        hotkeys.BindTileJumps(wanted)
            .TapError(err => MessageBox.Show(err, "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning));
    }

    // Allowed, as the Tiler itself is asked (StartTiling), so a copy without Pro has the keys while tiling is free.
    ValueList<TileJump> WantedTileJumps() =>
        manager!.State.Workspaces.Any(w => Core.Tiling.TilingGate.Acts(w, Core.Tiling.TilingGate.Allowed(Entitlement.Current.IsPro)))
            ? manager.TileJumps
            : [];

    // The tile shortcuts and `tile-jump` (Tiler.Jump.cs picks the window): activate it the way a click on its icon does,
    // then put the pointer in its middle, so the mouse starts from the window being looked at.
    //
    // Petre runs mousemaster, which centres the pointer after Alt+Tab. The two agree: the same point, and this is a single
    // move made only for this jump. Nothing here watches the foreground, so an Alt+Tab is left to mousemaster alone.
    Result<Maybe<WindowHandle>> JumpToTile(Core.Tiling.TileDirection direction) =>
        tiler is null || tileSurface is null
            ? Result.Failure<Maybe<WindowHandle>>("Tiling is not running.")
            : tiler.TileBeside(direction).Bind(found => found.Match(
                window => manager!.JumpTo(window, tileActivator)
                    .Tap(() => tileSurface.VisibleFrameOf(window)
                        .Tap(frame => tileSurface.MovePointer(frame.Left + frame.Width / 2, frame.Top + frame.Height / 2)))
                    .Map(() => found),
                () => Result.Success(found)));

    readonly WindowActivator tileActivator = new();

    void ExitApp()
    {
        // A restarting copy hands its permission questions to the next one FIRST (task 760a75f5, HandOverPermissions): an
        // update starts its successor before this exit and only that copy's 15 s wait for this process orders the two, so
        // the file must be written before the slower steps below (titles, rings, COM), or the successor may sweep the
        // slots before the file exists (the branch's review).
        HandOverPermissions();
        // Unsubscribed first: closing this raises RestoreRequested, and showing the bar again while
        // the app is shutting down would leave a window on screen with nothing behind it.
        if (standIn is { } window)
        {
            standIn = null;
            window.RestoreRequested -= RestoreBar;
            window.Close();
        }

        // First, so no remote command can start moving windows while the rest is being taken down.
        controlServer?.Dispose();
        // Hosting stops taking starts before the link goes (a start already running finishes on the pool, or dies with us).
        remoteHosting?.Dispose();
        remoteHosting = null;
        hostLoadReporter?.Dispose();
        hostLoadReporter = null;
        hostedCalls?.Dispose();
        hostedCalls = null;
        hostedActs?.Dispose();
        hostedActs = null;
        hostedTranscripts?.Dispose();
        hostedTranscripts = null;
        sessionMover?.Dispose();
        sessionMover = null;
        remoteRuns = null;
        hostedQuestionRelay?.Dispose();
        hostedQuestionRelay = null;
        hostedQuestionMirror?.Dispose();
        hostedQuestionMirror = null;
        hostedStarts?.Dispose();
        hostedStarts = null;
        picturesLink?.Dispose();
        picturesLink = null;
        // The remote link next (docs/superpowers/specs/2026-12-07-remote-sessions-design.md): its server frees its port and
        // its client closes the connection, so a restarting copy can bind the same port at once. ExitApp is synchronous on
        // the UI thread, so the async dispose runs on the pool and is waited for at most 6 seconds: the wait never needs the
        // UI thread (the host awaits with ConfigureAwait(false)), so it cannot deadlock, and a stuck socket cannot hold the
        // exit longer than that (it dies with the process).
        if (remoteLink is { } link)
        {
            remoteLink = null;
            try { Task.Run(() => link.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(6)); }
            catch (Exception ex) { ClickTrace.Write($"remote link did not close cleanly: {ex.Message}"); }
        }
        // Then the screen strips, before any window closes: each gives its band back to the shell (Undock) and then
        // closes, so no screen keeps a reserved band with nothing in it, and for good, so a settle or a state pulse
        // landing during the rest of the shutdown cannot dock a new one. Restart comes through here too.
        screenStrips?.RemoveAll();
        // ...and the focus rings: every border this app coloured goes back to Windows' default, and the frames close.
        // Before the bar closes, and for good: a rebuild during the rest of the shutdown finds them disposed.
        windowRings?.Dispose();
        // Then tiling, before anything else is torn down, so no re-tile runs against a half-closed app. The Tiler
        // first (it unsubscribes and narrows the hook to nothing), then the surface (which removes whatever hook
        // is left and stops its timers). Nulled so a licence refresh landing after this finds no Tiler to poke.
        tiler?.Dispose();
        tiler = null;
        tileSurface?.Dispose();
        tileSurface = null;
        manager?.RestoreAllTitles();  // leave every window as we found it
        // ...and Windows' taskbar flashing as we found it (see where Sync is wired in OnStartup). Petre: "if i
        // stop deskbar, it should bring back the taskbar". A no-op unless this copy was holding the switch. The
        // watch goes first, so its poll cannot take hold again behind this.
        quietTaskbarWatch?.Dispose();
        TaskbarFlashingSwitch.Sync(false);
        classNameSlots?.Dispose();
        // No more `claude` polls or resumes once the app is going; running Claude sessions are not touched.
        DisposeAssistants();
        usageInvestigations?.Dispose();
        memoryInvestigations?.Dispose(); lowMemory?.Dispose();
        claudeActions?.Dispose();
        commentWaker?.Dispose();
        // Every permission question left (none after a restart's handover, at the top) released: its hook script ends
        // printing nothing, and the terminal asks.
        permissionKeeper?.Dispose();
        promptSettle?.Dispose();
        orphanSweep?.Dispose();
        runningMark?.Dispose();
        pullRequestWatch?.Dispose();
        runningChangeWatch?.Dispose();
        deployRecipeWatch?.Dispose();
        ciNewsHeard?.Dispose();
        ciNews?.Dispose();
        repoWatchPoll?.Dispose();
        issueWatchPoll?.Dispose();
        claudeInbox?.Dispose();
        peopleNamer?.Dispose();
        taskIssueWriter?.Dispose();
        ownWorkspaceWatch?.Dispose();
        pullRequestButtons?.Dispose();
        claudeSessions?.Dispose();
        monitor?.Dispose();
        hotkeys?.Dispose(); // unregisters RegisterHotKey chords before the process exits
        quickFind?.Dispose();
        // The tasks panel: whether it is open is saved first, as it is, so an open panel opens again after the restart;
        // then its strip goes back to the shell and its window closes for good (TasksBoard.Shutdown).
        tasksBoard?.Shutdown();
        managerDock?.Shutdown();
        detachedStats?.CloseForGood();
        switcher?.Dispose(); // stops the release poll and closes the picker window
        trayIcon?.Dispose();
        // Released explicitly on the orderly exit path so a relaunch a moment later is never
        // refused. Windows would release it at process death anyway; being deterministic here
        // costs one line and removes any doubt about ordering.
        ReleaseInstanceMutexes();
        Shutdown();
    }

    // "Restart Deskbar", on the tray menu and the bar's background menu. Petre, after a colleague's bar stopped
    // switching workspaces and a restart cleared it: "i need to be able to restart deskbar". Until now the only
    // way was Exit and then the Start menu, and a stale virtual-desktop COM object after idle (ClickTrace's
    // `switch ... ok=False` note, and #148) is exactly the fault a restart is the remedy for, so the remedy
    // belongs where the fault shows. Separate from the bar's Restart Explorer on purpose: that one takes
    // seconds, closes folders and fixes the taskbar, and the desktop interop reconnects to a restarted Explorer
    // by itself.
    //
    // The same handover the update does (above), with this exe in place of the downloaded one, in the other
    // order: the successor is started FIRST, and only once it is running does this copy stand down. The update
    // releases the mutexes before starting because the version it starts may not understand the wait switch;
    // this exe does, so the successor waits for this process to be gone (RenameMigrator.AwaitParentExit) and
    // then for the mutex (OnStartup), and a successor that fails to start leaves this copy exactly as it was,
    // mutex held, bar up. The user asked for a restart, not an exit, and an app that vanishes because its
    // successor failed to start would look like the crash it was meant to cure.
    //
    // Then the ORDINARY exit path rather than a bare Shutdown, for the reason the update gives: it restores
    // every renamed window's title, so the successor's monitor finds the windows as the user named them and
    // not wearing names from a ledger it never saw. ProcessPath rather than a file on disk also serves the
    // Store build: a packaged process starting its own exe stays inside the package, as the crash relaunch
    // (CrashRelaunch.Start) already relies on.
    void RestartApp() => RestartInto(Environment.ProcessPath, "asked from a menu");

    // The restart itself, into `exe`: this copy's own exe for Restart Deskbar, the newest installed release for a test
    // build's "Restart into Deskbar x.y.z" (TestBuildMenu). One handover for both, so the test build's restart gets the
    // same order (successor first, this copy only stands down once it is running) and the same exit path. A release
    // understands the wait switch as this build does: every 2.x release has carried it since the update handover.
    void RestartInto(string? exe, string why)
    {
        ClickTrace.Write($"restart: {why}");
        var started = exe is not null
            ? Result.Try(
                () => System.Diagnostics.Process.Start(SuccessorStart(exe))?.Dispose(),
                e => $"Could not start a new copy of Deskbar: {e.Message}")
            : Result.Failure("Could not start a new copy of Deskbar: this process has no exe path.");
        if (started.IsFailure)
        {
            ClickTrace.Write($"restart: {started.Error}");
            MessageBox.Show($"{started.Error}\n\nThis copy keeps running.", "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ClickTrace.Write("restart: the next copy is started; this one is exiting");
        // The next copy takes over the permission cards (task 760a75f5, HandOverPermissions), but only when it is this
        // same exe: another exe (a test build handing over to a release) starts without DESKBAR_APPDATA (SuccessorStart),
        // so it reads another state folder and would never see the handover or the slots, whose scripts would then
        // wait a day with no card anywhere. Those are released as before (the branch's review).
        restarting = string.Equals(exe, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
        ExitApp();
        EndIfShutdownHangs();
    }

    // How the successor is started. Restarting into this same exe passes everything on, as Restart Deskbar always has.
    // Restarting into ANOTHER exe (a test build handing over to a release) starts it the way login would, for two
    // reasons a review found:
    // - Without the DESKBAR_* switches. A test build runs with DESKBAR_APPDATA pointed at a scratch profile (CLAUDE.md,
    //   Traps), and a release inheriting it would run against that profile, without the person's workspaces and tasks,
    //   and keep it through its own updates until the next sign-in. The trace, pro and pipe overrides are test switches
    //   too. Nothing else in the environment is touched: the rest is what this copy was itself given.
    // - In the release's own folder, not this copy's working folder. A process holds its working folder open, and the
    //   release lives for days, so the worktree it was started from could not be deleted until it exits.
    static System.Diagnostics.ProcessStartInfo SuccessorStart(string exe)
    {
        var start = new System.Diagnostics.ProcessStartInfo(exe, AwaitPreviousSwitch) { UseShellExecute = false };
        if (string.Equals(exe, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return start;
        start.WorkingDirectory = Path.GetDirectoryName(exe) ?? "";
        new[] { "DESKBAR_APPDATA", "DESKBAR_CONTROL_PIPE", "DESKBAR_PRO", "DESKBAR_PRO_REMINDER", "DESKBAR_TRACE" }
            .ToList()
            .ForEach(name => start.Environment.Remove(name));
        return start;
    }

    // TEST BUILDS (Deskbar task 7dd83c89; Core's TestBuild has the story). A copy a session built and started to show
    // Petre a change gets no updates: its patch number is the git height, far above any release's, so the update check
    // calls it current. One stayed on his screen all night with nothing saying what it was. Petre: "let there be a
    // clear marking that it's a test build somewhere and offer a restart to a regular build in the context menu".
    //
    // A test build is any copy that is neither single-file published (every GitHub release is: release.yml,
    // PublishSingleFile) nor the Store package (published as files, so RunsAsPublished alone would call it a test
    // build; Store packaging design: docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md).
    static bool IsTestBuild => !StartupRegistration.RunsAsPublished && !PackageIdentity.IsPackaged;

    // "Test build 2.6.208 (add-box-skills)": the worktree a session built it in, when it has one.
    static string TestBuildLabel => Core.Updates.TestBuild.Label(UpdateService.DisplayVersion, Environment.ProcessPath ?? "");

    // The newest installed release: Deskbar-<x.y.z>-win-x64.exe in the login entry's folder (wherever the person keeps
    // the releases, since only a published build writes that entry) and in %LOCALAPPDATA%\Programs\Deskbar, where the
    // owner's machine keeps them, for a login entry that is off. Listed afresh for each menu that is built and again on
    // the click (RestartIntoNewestRelease), because the tray menu is built once and kept. A folder that is missing or
    // unreadable adds nothing.
    static string? NewestInstalledRelease() =>
        Core.Updates.TestBuild.NewestRelease(
            new[]
                {
                    StartupRegistration.RegisteredExe is { } registered ? Path.GetDirectoryName(registered) : null,
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Deskbar"),
                }
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .SelectMany(folder => Result.Try(() => Directory.GetFiles(folder, "Deskbar-*-win-x64.exe")).GetValueOrDefault([])));

    // The top of both menus in a test build (TrayMenu.AddTestBuildItems), null in a release. The label names the release
    // found when the menu was built; the click looks again (RestartIntoNewestRelease), so a tray menu built at start
    // still starts the newest one, and one deleted since lands in the Check for updates answer instead of an error.
    TestBuildItems? TestBuildMenu() =>
        !IsTestBuild ? null
        : new TestBuildItems($"{TestBuildLabel}, gets no updates",
            NewestInstalledRelease() is { } release
                ? ($"Restart into Deskbar {Core.Updates.TestBuild.VersionOf(release)}", RestartIntoNewestRelease)
                : null);

    void RestartIntoNewestRelease()
    {
        if (NewestInstalledRelease() is { } release) RestartInto(release, $"from a test build into {release}");
        else AnswerAsTestBuild();
    }

    // "Check for updates…" in a test build: what it is, and the way onto a release (CheckForUpdateNow says why it does
    // not ask GitHub). The restart when a release is installed, the releases page when none is.
    void AnswerAsTestBuild()
    {
        if (NewestInstalledRelease() is { } release)
        {
            var version = Core.Updates.TestBuild.VersionOf(release);
            if (MessageBox.Show(
                    $"This copy of Deskbar is a test build ({TestBuildLabel}), and a test build gets no updates.\n\n" +
                    $"Restart into the installed Deskbar {version}? It then updates itself as usual.",
                    "Deskbar", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                RestartInto(release, $"from a test build into {release}, asked from Check for updates");
            return;
        }

        if (MessageBox.Show(
                $"This copy of Deskbar is a test build ({TestBuildLabel}), and a test build gets no updates. No installed release was found.\n\n" +
                "Open the releases page to download one?",
                "Deskbar", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            OpenUrl(UpdateService.ReleasesPage);
    }

    // Lets go of both single-instance mutexes, the new name and the old one, on the two ways this copy
    // stands down on purpose: the tray's Exit and the handover to an update. One method so the two
    // names can never be released on one path and forgotten on the other.
    //
    // ReleaseMutex only for a mutex this process OWNS. singleInstance is always owned by the time it is
    // set (the guard in OnStartup nulls it otherwise), but the old name may have been held by a 1.x
    // when this copy opened it, and releasing a mutex the thread does not own throws.
    void ReleaseInstanceMutexes()
    {
        // The copy that takes over once the mutex is free reads state.json and tasks.db, so the saves still queued
        // land first (DeferredWrites). Bounded, as the crash path's is, so a stuck disk cannot hold up an exit.
        if (saves?.Flush(TimeSpan.FromSeconds(5)) == false) ClickTrace.Write("exit: a save was still waiting after 5 s");

        if (singleInstance is { } held)
        {
            held.ReleaseMutex();
            held.Dispose();
            singleInstance = null;
        }

        if (legacyInstance is { } legacy)
        {
            if (legacyInstanceOwned) legacy.ReleaseMutex();
            legacy.Dispose();
            legacyInstance = null;
            legacyInstanceOwned = false;
        }
    }
}
