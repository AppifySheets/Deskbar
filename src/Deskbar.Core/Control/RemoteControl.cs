using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Bookmarks;
using Deskbar.Core.Domain;
using Deskbar.Core.Goals;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Control;

// Commands from OUTSIDE the app: another process asking the running Deskbar to do what its menus do.
//
// Petre: "i want you to add ability to create workspaces and move windows into them programatically, so
// that when i have a claude session start working in a new worktree, i can tell it to move the windows
// to a new workspace which it creates." Then: "expose all the commands that are available via context
// menu", "moving existing workspaces, renaming, etc."
//
// Every command calls the SAME WorkspaceManager method its menu item calls (ControlUsage names the menu
// item beside each one), so a remote rename or reorder obeys exactly the rules a click does, and the bar
// redraws from the same StateChanged. Nothing here keeps state of its own.
//
// Split by menu into partial files: workspaces (RemoteControl.Workspaces.cs), groups
// (RemoteControl.Groups.cs) and windows (RemoteControl.Windows.cs). This file holds the dispatch and the
// lookups they share.
//
// Runs on the app's UI thread, always: the manager is not thread-safe and its COM calls are STA. The
// pipe server is responsible for getting here through the dispatcher (see ControlPipeServer).
//
// Output is JSON for every success, because the expected caller is an agent that reads it back, and a
// plain sentence for every failure, because the expected reader of a failure is whoever is debugging.
//
// `launch` is how `start` starts a program, handed in by the composition root (ProgramStarter) because
// starting a process is the Windows side's business. It answers the new process's id, or null when the shell
// handed the request to something already running. Left null, as the tests that do not exercise `start`
// leave it, `start` refuses.
//
// `dump` writes the debug dump the tray's "Save debug dump" writes and answers the file's path. It reads the
// bar and the screens, which only the app can see, so the app hands it in; left null, `dump` refuses.
//
// `defaultBrowser` answers the default browser's exe for `open` (DefaultBrowser on the Windows side). Left null, `open`
// still works and always opens a link as usual.
//
// `identity` answers `version`: the running build's version, its exe path and whether it runs from the
// Microsoft Store package (docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md). Whether
// the process is packaged is the Windows side's business, so the app hands it in; left null, `version` refuses.
//
// `showFind` opens quick find with the given text already typed (`find`). The box is a window of the app's, so
// the app hands the opener in; left null, `find` refuses.
//
// `setStatsDetached` detaches the stats line into its window of its own, or puts it back (`stats detach|attach`).
// The window is the app's, so the app hands in how, as for `bar minimize`; left null, `stats` refuses.
//
// `setArranging` turns the bar's arrange mode on or off (`arrange on|off`, FloatingBar.Arrange.cs). The mode is the
// bar's, so the app hands in how, as for `stats`; left null, `arrange` refuses.
//
// `isPro` answers whether this build is Deskbar Pro, for `tile` only (tiling is a Pro feature). Entitlement
// is the Windows side's business, so the app hands it in; left null it means NOT Pro, so a caller that
// passes nothing never gets tiling.
//
// `tasks` is the task service for `task` (RemoteControl.Tasks.cs). Left null, every `task` command refuses.
//
// `setTileLocked` pins or unpins a tile (`pin-tile <hwnd> on|off`, the twin of the icon menu's "Pin here" / "Unpin";
// Tiler.Lock.cs; `lock-tile` is its old name and does the same). The pin is the Tiler's, which lives in the app, so the
// app hands in how; left null, both refuse.
//
// `setFloating` floats a window out of tiling or tiles it again (`float <hwnd> on|off`, the twin of the icon menu's
// "Float this window" and of Undo on the arrival label; Tiler.Float.cs). Left null, `float` refuses.
//
// `setTasksWindow` shows or hides the tasks panel (`tasks-window show|hide`, the twin of the bar's "All tasks";
// TasksBoard in the app). The panel is the app's, so the app hands in how; left null, `tasks-window` refuses.
//
// `longPath` expands an 8.3 short path (LongPath.Of on the Windows side), so a caller's folder is matched in its long
// form (FolderPath). Left null, folders are taken as given.
// `goals` is the goal service for `goal` and `task goal` (RemoteControl.Goals.cs; the goals planner,
// docs/superpowers/specs/2026-11-22-goals-planner-design.md). Left null, both refuse with "Goals are not available".
//
// `taskSessions` is how `task go`, `task start` and `task open-session` reach a task's Claude sessions (Task 9 of
// docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md): going to its workspace and its session's
// window, starting `claude --bg` in a folder and opening one session. Windows, terminals and `claude` are the app's
// business, so the app hands them in (ClaudeTaskActions); left null, the three refuse.
//
// `openTaskWindow` opens a task in its own window (`task open <id>`, the twin of the line menus' "Open in window"; task
// dca4ebeb, TasksBoard.OpenWindow in the app). Windows are the app's business; left null, `task open` refuses.
public sealed partial class RemoteControl(WorkspaceManager manager, Func<bool, Result>? setBarVisible = null, Func<ProgramLaunch, Result<int?>>? launch = null,
    Func<Result<string>>? dump = null, Func<Maybe<string>>? defaultBrowser = null,
    Func<(string Version, string? Exe, bool Packaged)>? identity = null,
    Func<string, Result>? showFind = null,
    Func<bool, Result>? setStatsDetached = null,
    Func<bool, Result>? setArranging = null,
    Func<bool>? isPro = null,
    TaskService? tasks = null,
    Func<WindowHandle, bool, Result>? setTileLocked = null,
    Func<WindowHandle, bool, Result>? setFloating = null,
    Func<bool, Result>? setTasksWindow = null,
    Func<string, string>? longPath = null,
    GoalService? goals = null,
    TaskSessionCommands? taskSessions = null,
    CommentInbox? inbox = null,
    Func<TaskItem, Result>? openTaskWindow = null,
    // `tasks-window stats` (task 521d2b07): the tasks panel opened on its Stats view, the twin of the toolbar's Stats
    // switch. The panel is the app's, so the app hands in how; left null, `tasks-window stats` refuses.
    Func<Result>? showTasksStats = null,
    // `bookmark open` and `open-all` (RemoteControl.Bookmarks.cs), and the `running` flag of `bookmark list`: the same
    // BookmarkOpener the bar's chips click through. Starting programs is the app's business, so the app hands it in; left
    // null, open and open-all refuse and `list` reports nothing as running.
    BookmarkOpener? bookmarks = null,
    // Allow / Deny from a task's page: the permission questions on show and their slots (PermissionDesk), which
    // `claude-permission` registers into. Left null, the verb answers nothing and every question stays in the terminal.
    PermissionDesk? permissions = null,
    // `tile-jump <direction>` (RemoteControl.Windows.cs), the twin of the four tile shortcuts (Tiler.Jump.cs): activates the
    // tile beside the active one and answers it, or none when nothing lies that way. Left null, `tile-jump` refuses.
    Func<Tiling.TileDirection, Result<Maybe<WindowHandle>>>? jumpToTile = null,
    // `report` (RemoteControl.Report.cs, task c28ed674): opens "Report a problem…" with the text filled in and sends it,
    // answering the report's id. The window and the network are the app's business; left null, `report` refuses.
    Func<string, Result<string>>? fileReport = null,
    // THE WAKE LEDGER (WakeLog in the app; Deskbar task ec5efb52, section 1 of
    // docs/superpowers/specs/2026-11-29-usage-watch-design.md): a Stop's nudge (set-aside or parked, Nudge in
    // RemoteControl.ClaudeHook.cs) is recorded here once it was sent. Left null, nothing is recorded.
    Action<WakeEntry>? recordWake = null,
    // `usage`'s dead reckoning (usage pacing step 2, UsageReckoning): the estimate ClaudeSessions keeps in memory, read
    // when the command arrives. Left null, or null before the first sum, `usage` reports the reading alone.
    Func<Tasks.UsageEstimate?>? usageEstimate = null,
    // `usage`'s pace (usage pacing step 3, UsagePace): ClaudeSessions' decision now and how much of its own work waits for
    // a slot, read when the command arrives (on the UI thread, like every request). Left null, `usage` has no pace.
    Func<(Tasks.PaceDecision Pace, int Waiting)?>? usagePace = null,
    // Whether Deskbar's own automatic work is stopped (usage pacing step 3: the pace is 0, inside a reserve or the usage
    // watch's hold). The Stop hook's set-aside and parked nudges then let the Stop through without a nudge. Left null,
    // never.
    Func<bool>? automaticWorkStopped = null,
    // Whether a task is a priority task Deskbar may wake now (Deskbar task 861bbb5a, ClaudeSessions.PriorityRuns): its
    // session's Stop is still nudged while automaticWorkStopped holds the others' (Nudge). Left null, no task is.
    Func<Guid, bool>? priorityRuns = null,
    // `usage log` (task 3206e543, RemoteControl.Usage.cs): the usage log's events as kept now (UsageLog.Events). Left
    // null, `usage log` refuses.
    Func<IReadOnlyList<Tasks.UsageEvent>>? usageEvents = null,
    // `report - --session <id>` (RemoteControl.Report.cs, Deskbar task 97354d8c): a Claude session's own report, sent in
    // the background with no window and no dump, its outcome written folded on the task named (Reporting.SessionReport).
    // Answers the report's id at once. The network is the app's business; left null, the --session form refuses.
    Func<string, Maybe<Guid>, Result<string>>? fileSessionReport = null,
    // `usage`'s lastAttempt (Deskbar-reports #31, UsageAttempt): what the usage meter's last attempt came to, kept in
    // memory by ClaudeSessions. Left null, or null before the first attempt, `usage` says there was none.
    Func<Tasks.UsageAttempt?>? usageAttempt = null,
    // `folder` (RemoteControl.Folder.cs, Deskbar task fa5dee8a), the row menu's Folder submenu: the folders it offers and
    // its "Always start here", which also trusts the folder for Claude Code. Claude Code's files and the editors are the
    // app's business, so the app hands them in; left null, `folder` stores a folder without trusting it and offers only
    // the workspace's own.
    WorkspaceFolderCommands? workspaceFolders = null,
    // `remote ...` (RemoteControl.Remote.cs, remote sessions link plan task 6): the running link between two PCs, which is
    // the app's object. Left null, the commands that need it refuse; the three that only change a setting still work.
    IRemoteLink? remote = null,
    // `task open <id> --new-workspace` (Deskbar task fdbc8832): the twin of "Open in a new workspace" on a line's menu, the
    // task's page in a new throwaway workspace below the one in front (TasksBoard.OpenInNewWorkspace in the app). Windows
    // are the app's business; left null, it refuses as `task open` does.
    Func<TaskItem, Result>? openTaskInNewWorkspace = null,
    // `task own-workspace <id>` (Deskbar task 683b662c): the twin of "Own workspace" on a line's menu, the task's own
    // workspace made below its workspace and its windows moved in (TasksBoard.MakeOwnWorkspace in the app). Windows are
    // the app's business; left null, it refuses as `task open` does.
    Func<TaskItem, Result>? makeOwnWorkspace = null,
    // `voice-microphone` (RemoteControl.Voice.cs, Deskbar task 7387962b): the microphones Windows has now. Devices are
    // the Windows layer's (Deskbar.Windows.Voice.Microphones); left null, the list is empty, so only `default` and
    // `status` work.
    Func<IReadOnlyList<Voice.Microphone>>? microphones = null,
    // `task new-from <url>` (Deskbar task 05f05836, the "Start a Deskbar task" button; spec
    // docs/superpowers/specs/2026-12-10-task-issue-design.md, "The button"): the app makes or finds the task for a GitHub
    // thread (TaskFromThread) and opens its window. Reading the thread takes a gh call, and a control command answers on the
    // UI thread, so the app starts the work and this returns at once; a failure is shown by the app. Left null, it refuses.
    Func<Tasks.IssueLink, Result>? openThreadTask = null,
    // THE BUTTON ON A PULL REQUEST (task issue button, spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "The
    // button"): called once for each pull request NEWLY put on a task, by the hook's `gh pr create` or by `task pr`, with
    // the pull request (Kind PullRequest) and the task's id. The app puts the button atop the description (it works off the
    // UI thread). Left null, nothing is done. A pull request the task already listed does not call it again.
    Action<Tasks.IssueLink, Guid>? pullRequestRecorded = null,
    // `claude-account` (RemoteControl.ClaudeAccounts.cs, Deskbar task 6ff7038b): the stored Claude sign-ins and switching
    // between them, the twin of the tray's "Claude account" submenu. Claude Code's files and DPAPI are the app's business
    // (ClaudeAccountSwitch); left null, `claude-account` refuses.
    IClaudeAccounts? claudeAccounts = null,
    // `main-pc this` (RemoteControl.ClaudeHook.cs, Deskbar task 8875a256): makes this PC the main one, the PC that takes GitHub
    // threads labelled claude, by writing the login's gist (App.MakeThisPcMain, the same helper Manage's button uses).
    // GitHub is the app's business; left null, `main-pc this` refuses and `main-pc status` still answers.
    Func<Task<Result<string>>>? makeMainPc = null)
{
    // `longPath` turns an 8.3 short path into its long form (GetLongPathNameW, LongPath on the Windows side), for
    // FolderPath. Left null, a path is taken as it is, which is all a test that names long paths needs.
    string LongPath(string path) => longPath?.Invoke(path) ?? path;

    // A caller's folder in the one form it is matched and stored in (FolderPath), or null for none.
    string? Folder(string? raw) => FolderPath.Normalise(raw, LongPath) is { Length: > 0 } folder ? folder : null;

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    // The client's trailing `--caller-session <id>` (ControlArguments.WithCallerSession, remote sessions step 4) is taken off
    // first, so no handler below ever sees it. It is read here for one thing: on a PC that runs sessions for another, a
    // `task`, `report`, `project` or `goal` from such a session belongs to the other PC's task list and is carried there
    // (Hosted, ControlArguments.AboutTheCallerSession).
    public ControlReply Execute(IReadOnlyList<string> args)
    {
        if (args.Count == 0) return ControlReply.Fail(ControlUsage.Text);
        var (plain, callerSession) = ControlArguments.SplitCallerSession(args);
        if (plain.Count == 0) return ControlReply.Fail(ControlUsage.Text);
        // Kept for the length of this call only (CallerSession below), and put back after, since a COM call inside a
        // handler can pump the queue and run another Execute in the middle of this one.
        var outer = caller;
        caller = string.IsNullOrWhiteSpace(callerSession) ? null : callerSession.Trim();
        try
        {
            return HostedCommand(plain, callerSession).GetValueOrDefault(() => Dispatch(plain[0].ToLowerInvariant(), plain.Skip(1).ToArray()));
        }
        finally
        {
            caller = outer;
        }
    }

    // The Claude session the running call came from (its `--caller-session`), or null for one from outside a session. One
    // reader so far: `task restart` from the task's own session waits for its turn to end (Deskbar-reports #108).
    string? caller;

    // A HOSTED SESSION'S `task`, `report`, `project` OR `goal` (remote sessions step 4, plan docs/superpowers/plans/2026-12-10-remote-sessions-step4.md):
    // the session is the CALLER's own (--caller-session), and only for a caller that does not say (an older client) the one
    // the command names with --session. Never the named one over the caller (review of PR A, finding 4): another session on
    // this PC, the manager most of all, naming a hosted session with --session would otherwise act on the paired PC's task
    // as that session, past the manager's guards. When this PC runs the session for a task on the paired PC, the command
    // goes there (TaskSessionCommands.Hosted answers Pending, or what the session is told when it cannot go); otherwise
    // None and the command runs here as it always did. Hooks have their own gate in ClaudeHook, after the keep-warm split.
    Maybe<ControlReply> HostedCommand(IReadOnlyList<string> args, string? callerSession)
    {
        // The verbs that carry the caller's session (ControlArguments.AboutTheCallerSession): `task`, `report`, and the task
        // list's `project` and `goal` (Deskbar-reports #132 and #133). Every other verb is about this PC's own bar and windows.
        if (taskSessions is null || !ControlArguments.AboutTheCallerSession.Contains(args[0], StringComparer.OrdinalIgnoreCase))
            return Maybe<ControlReply>.None;
        var named = Enumerable.Range(0, args.Count - 1).Where(i => args[i] == "--session").Select(i => args[i + 1]).LastOrDefault();
        var session = (callerSession ?? named)?.Trim();
        var from = Enumerable.Range(0, args.Count - 1).Where(i => args[i] == "--from").Select(i => args[i + 1]).LastOrDefault();
        return string.IsNullOrEmpty(session)
            ? Maybe<ControlReply>.None
            : taskSessions.Hosted(new HostedCaller(session, Folder(from), args, Hook: false));
    }

    // One arm per command, matched on the verb AND the shape of its arguments, so a command given the
    // wrong number of them falls through to the arm that prints that command's own usage line.
    ControlReply Dispatch(string verb, string[] rest) => (verb, rest) switch
    {
        ("workspaces", []) => Workspaces(),
        ("windows", []) => Windows(),
        ("desktops", []) => Desktops(),
        ("version", []) => Version(),
        ("find", _) => Find(string.Join(' ', rest)),

        ("create", _) => ControlArguments.ParseCreate(rest).Match(Create, ControlReply.Fail),
        ("move", _) => ControlArguments.ParseMove(rest).Match(Move, ControlReply.Fail),
        ("start", _) => ControlArguments.ParseStart(rest).Match(Start, ControlReply.Fail),
        ("open", _) => ControlArguments.ParseOpen(rest).Match(Open, ControlReply.Fail),
        ("attention", []) => Attention(null),
        ("attention", ["--from", var folder]) => Attention(folder),
        // Claude Code's hooks (RemoteControl.ClaudeHook.cs): the hook's JSON and the session's folder.
        (ControlArguments.ClaudeHookVerb, _) => ClaudeHook(rest),
        // A session's comment waiter registering (RemoteControl.ClaudeHook.cs, ClaudeWait).
        (ControlArguments.ClaudeWaitVerb, _) => ClaudeWait(rest),
        // A comment handed to a working session at its next step (RemoteControl.ClaudeHook.cs, ClaudeMail; task 7bd78518).
        (ControlArguments.ClaudeMailVerb, _) => ClaudeMail(rest),
        // A call auto mode refused, made again: it goes to the user's approval (RemoteControl.Refused.cs; task 686bc5c6).
        (ControlArguments.ClaudeRetryVerb, _) => ClaudeRetry(rest),
        // A permission hook registering its question (RemoteControl.Permission.cs). There is no verb that answers one.
        (ControlArguments.ClaudePermissionVerb, _) => ClaudePermission(rest),
        ("task", _) => Task(rest),
        // A hosted session's caller asking whether the paired PC has answered its call yet (ControlReply.Pending; remote
        // sessions step 4). The app answers it before the dispatcher; this arm is the same answer for every other caller.
        (ControlArguments.ProxyWaitVerb, [var ticket]) => taskSessions?.ProxyWait(ticket) ?? HostedCalls.ForPoll(HostedCalls.Unknown),
        // The Sort menu's twin (task b6afd4f1): `tasks-window sort <how>`.
        ("tasks-window", ["sort", var how]) => TasksWindowSort(how),
        ("tasks-window", [var state]) => TasksWindow(state),
        ("goal", _) => Goal(rest),
        ("project", _) => Project(rest),
        // Bookmarks (RemoteControl.Bookmarks.cs); BookmarkArguments prints the usage lines for a malformed one.
        ("bookmark", _) => BookmarkCommand(rest),
        // A bare `tasks-window` (or one with too many words) gets its own usage line, not the whole usage.
        ("tasks-window", _) => ControlReply.Fail(ControlUsage.LineFor("tasks-window")),

        ("rename", [var workspace, var name]) => Rename(workspace, name),
        ("reorder", [var workspace, var where]) => Reorder(workspace, where),
        ("fold", [var workspace]) => SetRowFolded(workspace, true),
        ("unfold", [var workspace]) => SetRowFolded(workspace, false),
        ("pin-workspace", [var workspace]) => SetRowPinned(workspace, true),
        ("unpin-workspace", [var workspace]) => SetRowPinned(workspace, false),
        ("jump", [var workspace]) => Jump(workspace),
        ("tile", [var workspace]) => SetRowTiled(workspace, true),
        ("untile", [var workspace]) => SetRowTiled(workspace, false),
        ("tile-jump", [var direction]) => TileJump(direction),
        ("even", [var workspace]) => EvenOutRow(workspace),
        ("reset-grid", [var workspace]) => ResetGridRow(workspace),
        // Only the literal words on and off match; anything else falls through to the "Wrong arguments" reply with the usage line.
        ("keep-space", [var workspace, "on"]) => SetRowKeepsSpace(workspace, true),
        ("keep-space", [var workspace, "off"]) => SetRowKeepsSpace(workspace, false),
        ("color", [var workspace, var colour]) => Colour(workspace, colour),
        ("delete", [var workspace]) => Delete(workspace, closeWindows: false),
        ("delete", [var workspace, "--close-windows"]) => Delete(workspace, closeWindows: true),
        ("switch", [var workspace]) => Switch(workspace),
        // The row menu's Folder submenu (RemoteControl.Folder.cs). The words none, show-hidden and hide come before the
        // path arm, which takes any other second word as a folder, and match in any case (only the verb is lowered). A
        // `hide` with no path gets the usage lines, not "'hide' is not an absolute path".
        ("folder", [var workspace]) => FolderOf(workspace),
        ("folder", [var workspace, var word]) when FolderWord(word, "none") => ClearFolder(workspace),
        ("folder", [var workspace, var word]) when FolderWord(word, "show-hidden") => ShowHiddenFolders(workspace),
        ("folder", [_, var word]) when FolderWord(word, "hide") => ControlReply.Fail($"Wrong arguments for folder.\n{ControlUsage.LineFor("folder")}"),
        ("folder", [var workspace, var word, var path]) when FolderWord(word, "hide") => HideFolder(workspace, path),
        ("folder", [var workspace, var path]) => SetFolder(workspace, path),

        ("group-create", [var name, var first]) => GroupCreate(name, first),
        ("group-join", [var workspace, var group]) => GroupJoin(workspace, group),
        ("group-leave", [var workspace]) => GroupLeave(workspace),
        ("group-rename", [var group, var name]) => GroupRename(group, name),
        ("group-color", [var group, var colour]) => GroupColour(group, colour),
        ("group-fold", [var group]) => GroupFold(group, true),
        ("group-unfold", [var group]) => GroupFold(group, false),
        ("group-reorder", [var group, var where]) => GroupReorder(group, where),
        ("ungroup", [var group]) => Ungroup(group),

        ("name-desktop", [var desktop, var name]) => NameDesktop(desktop, name),

        ("rename-window", [var hwnd, var name]) => RenameWindow(hwnd, name),
        ("rename-app", [var hwnd, var name]) => RenameApp(hwnd, name),
        ("rename-pattern", [var pattern, var name]) => RenamePattern(pattern, name),
        ("name-by-folder", [var hwnd, var onOff]) => NameByFolder(hwnd, onOff),
        ("remember-workspace", [var hwnd, var onOff]) => RememberWorkspace(hwnd, onOff),
        ("split-last", [var hwnd, var onOff]) => SplitLast(hwnd, onOff),
        ("restore-title", [var hwnd]) => RestoreTitle(hwnd),
        ("break-out", [var hwnd]) => BreakOut(hwnd),
        ("pin-tile", [var hwnd, var onOff]) => LockTile(hwnd, onOff, "pin-tile"),
        ("lock-tile", [var hwnd, var onOff]) => LockTile(hwnd, onOff, "lock-tile"),
        ("float", [var hwnd, var onOff]) => Float(hwnd, onOff),
        ("keep-clear", []) => KeepClearList(),
        ("keep-clear", [var screen, var onOff]) => KeepClear(screen, onOff),
        ("keep-clear", [var screen, var allowOrNot, var app]) => KeepClearApp(screen, allowOrNot, app),
        ("break-out-screen", [var screen]) => BreakOutScreen(screen),
        ("pin", [var hwnd]) => Pin(hwnd, pin: true),
        ("unpin", [var hwnd]) => Pin(hwnd, pin: false),
        ("close-window", [var hwnd]) => CloseWindow(hwnd),
        ("force-close", [var hwnd]) => ForceClose(hwnd),
        ("close-all", [var hwnd]) => CloseAll(hwnd),
        ("restart-app", [var hwnd]) => RestartApp(hwnd),

        ("bar", [var state]) => Bar(state),
        ("stats", [var state]) => Stats(state),
        ("arrange", [var state]) => Arrange(state),
        ("window-lines", [var mode]) => WindowLines(mode),
        ("window-list", [var place]) => WindowList(place),
        ("collapsed-click", [var mode]) => CollapsedClick(mode),
        ("full-screen", [var mode]) => FullScreen(mode),
        ("claude-skill", [var onOff]) => ClaudeSkill(onOff),
        ("claude-tasks", [var onOff]) => ClaudeTasks(onOff),
        ("claude-resume", [var onOff]) => ClaudeResume(onOff),
        ("claude-permissions", [var onOff]) => ClaudePermissions(onOff),
        // Whether a session picks a plan's execution method itself (task 1d9b2ce5, RemoteControl.ClaudeHook.cs).
        ("claude-plan-choice", [var onOff]) => ClaudePlanChoice(onOff),
        // Whether only the sessions Deskbar started get a task (task 00cf2ab1, RemoteControl.ClaudeHook.cs).
        ("claude-own-sessions-only", [var onOff]) => ClaudeOwnSessionsOnly(onOff),
        ("claude-shorten-titles", [var onOff]) => ClaudeShortensTitles(onOff),
        ("claude-model", []) => ClaudeModel(Maybe<string>.None),
        ("claude-model", [var model]) => ClaudeModel(model),
        ("claude-max-sessions", []) => ClaudeMaxSessions(Maybe<string>.None),
        ("claude-max-sessions", [var max]) => ClaudeMaxSessions(max),
        ("usage", []) => Usage(),
        // Keeping waiting sessions' caches warm (task c7626c04, RemoteControl.ClaudeHook.cs): the setting, or what is kept.
        ("keep-warm", [var keepWarm]) => KeepWarmCommand(keepWarm),
        // The sound when a task asks the user something (Deskbar-reports #12, RemoteControl.ClaudeHook.cs): the setting.
        ("question-sound", []) => QuestionSoundCommand("status"),
        ("question-sound", [var questionSound]) => QuestionSoundCommand(questionSound),
        // Voice notes' two settings in Manage (RemoteControl.Voice.cs): the language and whether recordings are kept.
        ("voice-language", []) => VoiceLanguageCommand("status"),
        ("voice-language", [var voiceLanguage]) => VoiceLanguageCommand(voiceLanguage),
        ("voice-keep", []) => VoiceKeepCommand("status"),
        ("voice-keep", [var voiceKeep]) => VoiceKeepCommand(voiceKeep),
        ("voice-microphone", []) => VoiceMicrophoneCommand("status"),
        ("voice-microphone", [var voiceMicrophone]) => VoiceMicrophoneCommand(voiceMicrophone),
        ("voice-gemini", []) => VoiceGeminiCommand("status"),
        ("voice-gemini", [var voiceGemini]) => VoiceGeminiCommand(voiceGemini),
        // Keeping the manager running for the phone app (task 21fa2d8a, RemoteControl.ClaudeHook.cs): the setting.
        // The team intake the Claude inbox takes labelled, unassigned issues from (PR comment watch part 2,
        // RemoteControl.ClaudeHook.cs): Manage's "Team intake" box.
        ("intake", var intakeWords) => IntakeCommand(intakeWords),
        // The user's Claude Duet chat, which the project assistants message (Deskbar-reports #174, #175): Manage's box.
        ("duet-chat", var duetChatWords) => DuetChatCommand(duetChatWords),
        // The main PC, the one PC of this gh login that takes labelled threads (Deskbar task 8875a256, MainPc in Core).
        ("main-pc", var mainPcWords) => MainPcCommand(mainPcWords),
        // The per-owner and per-repository switches for a GitHub issue per task (task-issue design, TaskIssueRepos).
        ("task-issues", var taskIssueWords) => TaskIssuesCommand(taskIssueWords),
        // Per-repository settings (Deskbar#1409): today the one switch "merge is enough" (Tasks/MergeIsEnough.cs).
        ("repo", var repoWords) => RepoCommand(repoWords),
        // The link to another PC (remote sessions design, RemoteControl.Remote.cs): status, the role, pairing, the folders.
        ("remote", var remoteWords) => RemoteCommand(remoteWords),
        // The usage watch's investigator (step 2 of docs/superpowers/specs/2026-11-29-usage-watch-design.md,
        // RemoteControl.Usage.cs): a trip by hand, the investigator's one alert, and its two settings.
        ("usage", ["investigate", .. var note]) => UsageInvestigate(note),
        ("usage", ["alert", .. var words]) => UsageAlert(words),
        // The usage audit (task 1fa9d1fd, RemoteControl.Usage.cs): where a window's points went, the bar button's twin.
        ("usage", ["audit", .. var range]) => UsageAuditCommand(range),
        // The usage log (task 3206e543): what happened to usage and throttling, when and why.
        ("usage", ["log", .. var options]) => UsageLogCommand(options),
        ("usage-investigator-model", []) => UsageInvestigatorModel(Maybe<string>.None),
        ("usage-investigator-model", [var model]) => UsageInvestigatorModel(model),
        ("usage-investigations-per-day", []) => UsageInvestigationsPerDay(Maybe<string>.None),
        ("usage-investigations-per-day", [var perDay]) => UsageInvestigationsPerDay(perDay),
        // The memory investigator (docs/superpowers/specs/2026-12-05-memory-investigator-design.md, RemoteControl.Memory.cs): a
        // trip by hand, the snapshot, the guarded stop and the one alert, and its two settings.
        ("memory", ["investigate", .. var note]) => MemoryInvestigateCommand(note),
        ("memory", ["processes", .. var extra]) => MemoryProcessesCommand(extra),
        ("memory", ["stop", .. var words]) => MemoryStopCommand(words),
        ("memory", ["alert", .. var words]) => MemoryAlertCommand(words),
        ("memory-investigator-model", []) => MemoryInvestigatorModel(Maybe<string>.None),
        ("memory-investigator-model", [var model]) => MemoryInvestigatorModel(model),
        ("memory-investigations-per-day", []) => MemoryInvestigationsPerDay(Maybe<string>.None),
        ("memory-investigations-per-day", [var perDay]) => MemoryInvestigationsPerDay(perDay),
        // The usage watch's alarm (step 1 of docs/superpowers/specs/2026-11-29-usage-watch-design.md, section 2;
        // RemoteControl.UsageAlarm.cs): its signals now, one's threshold, or a trip by hand for the live check.
        ("usage-alarm", []) => UsageAlarmShow(),
        ("usage-alarm", ["test", var signal]) => UsageAlarmTest(signal),
        ("usage-alarm", [var signal, var value]) => UsageAlarmSet(signal, value),
        // The usage watch's hold (section 3, RemoteControl.UsageAlarm.cs): whether Deskbar's own work is held and why,
        // and letting go of it.
        ("usage-hold", []) => UsageHoldShow(),
        ("usage-hold", ["off"]) => UsageHoldOff(),

        ("usage-pace", [var onOff]) => UsagePaceSetting(onOff),
        ("usage-reserve", []) => Success(DescribeUsagePace()),
        ("usage-reserve", [var percent]) => UsageReserve(percent, week: false),
        ("usage-reserve-week", []) => Success(DescribeUsagePace()),
        ("usage-reserve-week", [var percent]) => UsageReserve(percent, week: true),
        // The machine-busy hold (task c454d19a, RemoteControl.MachineBusy.cs).
        ("machine-busy", []) => Success(DescribeMachineBusy()),
        ("machine-busy", [var word]) => MachineBusySetting(word),
        ("machine-busy-cpu", []) => Success(DescribeMachineBusy()),
        ("machine-busy-cpu", [var percent]) => MachineBusyNumber("machine-busy-cpu", percent, manager.SetMachineBusyCpu),
        ("machine-busy-memory", []) => Success(DescribeMachineBusy()),
        ("machine-busy-memory", [var percent]) => MachineBusyNumber("machine-busy-memory", percent, manager.SetMachineBusyMemory),
        ("machine-busy-minutes", []) => Success(DescribeMachineBusy()),
        ("machine-busy-minutes", [var minutes]) => MachineBusyNumber("machine-busy-minutes", minutes, manager.SetMachineBusyMinutes),
        // Closed tasks' worktrees (task f3a15645, RemoteControl.Cleanup.cs). `cleanup` only starts a sweep and `cleanup report`
        // reads it, so both are quick like every other verb.
        ("worktree-cleanup", [] or ["status"]) => Success(DescribeWorktreeCleanup()),
        ("worktree-cleanup", [var word]) => WorktreeCleanupSetting(word),
        ("cleanup", _) => Cleanup(rest),
        ("focus-ring", [var onOff]) => FocusRing(onOff),
        ("spill-limit", []) => Success(DescribeSpillLimit()),
        ("spill-limit", [var limit]) => SpillLimit(limit),
        ("see-through", [var onOff]) => SeeThrough(onOff),
        ("theme", [var name]) => ThemeTo(name),
        ("previous-workspace", [var onOff]) => PreviousWorkspace(onOff),

        // Report a problem… without the window's hands (RemoteControl.Report.cs): the text and the caller's folder.
        ("report", _) => Report(rest),

        // Switching Claude subscriptions (RemoteControl.ClaudeAccounts.cs), the tray's "Claude account" submenu.
        ("claude-account", [] or ["list"]) => ClaudeAccountsList(),
        ("claude-account", ["use", _, ..]) => ClaudeAccountUse(string.Join(" ", rest.Skip(1))),
        ("claude-account", ["forget", _, ..]) => ClaudeAccountForget(string.Join(" ", rest.Skip(1))),
        ("claude-account", ["sign-in"]) => ClaudeAccountSignIn(),

        // The file is the answer, not a window: whoever asked through the pipe reads it back from the path.
        ("dump", []) => dump is null
            ? ControlReply.Fail("A debug dump cannot be written from here.")
            : dump().Match(file => Success(new { file }), ControlReply.Fail),

        ("help" or "--help" or "-h" or "/?", _) => new ControlReply(ControlReply.Ok, ControlUsage.Text),
        _ when ControlUsage.IsVerb(verb) => ControlReply.Fail($"Wrong arguments for {verb}.\n{ControlUsage.LineFor(verb)}"),
        _ => ControlReply.Fail($"unknown command '{verb}'.\n\n{ControlUsage.Text}"),
    };

    // --- lookups shared by every command ------------------------------------------------------

    // Names are compared the way the manager compares them for collisions (trimmed, ignoring case), so
    // "find" and "already exists" can never disagree. An id works too, for a caller holding one from a
    // listing, since two workspaces can be renamed into each other's old names between calls.
    Maybe<Workspace> FindWorkspace(string nameOrId) =>
        manager.State.Workspaces.TryFirst(w => Matches(w.Name, w.Id, nameOrId));

    Result<Workspace> WorkspaceNamed(string nameOrId) =>
        FindWorkspace(nameOrId).ToResult($"There is no workspace named '{nameOrId}'. `workspaces` lists them.");

    Result<Group> GroupNamed(string nameOrId) =>
        manager.State.Groups.TryFirst(g => Matches(g.Name, g.Id, nameOrId)).ToResult(
            manager.State.Groups.Count == 0
                ? $"There is no group named '{nameOrId}'; there are no groups yet. group-create makes one."
                : $"There is no group named '{nameOrId}'. The groups are: {string.Join(", ", manager.State.Groups.Select(g => g.Name))}.");

    // Only windows the app knows: a handle it has never seen is either closed or not a taskbar window,
    // and nothing the menus do applies to either.
    Result<WindowInfo> WindowAt(string raw) =>
        ControlArguments.Handle(raw).Bind(handle => manager.KnownWindows.TryFirst(w => w.Handle == handle)
            .ToResult($"No open window has handle {raw}. `windows` lists them."));

    static bool Matches(string name, Guid id, string nameOrId) =>
        name.Trim().Equals(nameOrId.Trim(), StringComparison.OrdinalIgnoreCase)
        || (Guid.TryParse(nameOrId, out var asId) && asId == id);

    // --- what a reply says about things --------------------------------------------------------

    // A workspace as every command reports it, read back from the state AFTER the change, so the reply
    // is where it actually ended up rather than where it was asked to go.
    object Describe(Guid workspaceId)
    {
        var workspace = manager.State.Workspaces.First(w => w.Id == workspaceId);
        var group = manager.State.GroupOf(workspaceId);
        return new
        {
            name = workspace.Name,
            id = workspace.Id,
            group = group?.Name,
            row = manager.RowOf(workspaceId).GetValueOrDefault(),
            // Position inside the group's box, from 1, for a grouped workspace: the number `reorder`
            // takes for it.
            groupPosition = group is null ? (int?)null : manager.State.MembersOf(group.Id).ToList().FindIndex(m => m.Id == workspaceId) + 1,
            color = workspace.Color,
            folded = workspace.Folded,
            pinned = workspace.Pinned,
            current = manager.CurrentWorkspaceId == workspaceId,
            // Tiling's two per-workspace switches, so `keep-space` (and every other command) replies with the state it
            // left them in, as the rest of this description does (final review, M5).
            tiled = workspace.Tiled,
            keepsSpace = workspace.TileKeepsSpace,
            // The folder its new tasks start Claude in (Workspace.Folder), so an agent running `task start` can see why
            // a task went where it did (task 50b61120). Null when none is set.
            folder = workspace.Folder,
        };
    }

    object DescribeGroup(Guid groupId)
    {
        var group = manager.State.Groups.First(g => g.Id == groupId);
        return new
        {
            name = group.Name,
            id = group.Id,
            color = group.Color,
            folded = group.Folded,
            members = manager.State.MembersOf(groupId).Select(m => m.Name),
            row = manager.State.MembersOf(groupId).Select(m => manager.RowOf(m.Id).GetValueOrDefault()).FirstOrDefault(),
        };
    }

    static string Hex(WindowHandle handle) => $"0x{(long)handle.Value:X}";

    static ControlReply Success(object value) => new(ControlReply.Ok, Serialize(value));

    static ControlReply Reply(Result result, Func<object> describe) =>
        result.IsSuccess ? Success(describe()) : ControlReply.Fail(result.Error);

    // The running build as JSON. The CI smoke step reads "packaged" from here to prove the installed
    // package really runs with package identity.
    ControlReply Version() =>
        identity?.Invoke() is { } build
            ? Success(new { version = build.Version, exe = build.Exe, packaged = build.Packaged })
            : ControlReply.Fail("version is not available in this build");

    // Quick find, opened from outside: every word after `find` becomes the box's text, joined by single spaces,
    // which is exactly how the box splits it again (FindQuery).
    ControlReply Find(string text) =>
        showFind is null
            ? ControlReply.Fail("This copy of Deskbar cannot open quick find.")
            : Reply(showFind(text), () => new { opened = "quick find", text });

    static string Serialize(object value) => JsonSerializer.Serialize(value, Json);
}
