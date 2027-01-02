using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Goals;
using WindowHandle = Deskbar.Core.Domain.WindowHandle;
using Deskbar.Core.Persistence;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE TASKS WINDOW'S CONTROLLER. Design: docs/superpowers/specs/2026-11-22-tasks-board-design.md, sections "The window",
// "Comments", "Statuses" and "Going to a session". Mockup: .superpowers/brainstorm/876-1795339550/content/tasks-window.html.
// The window (TasksWindow) only draws; this decides what it shows and what each click does, the split Quick find has
// (QuickFind and QuickFindWindow).
//
// THE WINDOW IS THE DOCKED TASKS PANEL (docs/superpowers/specs/2026-11-23-tasks-panel-design.md, "The panel window" and
// "Opening and closing"; plan 2026-11-23-tasks-panel, Task 6). It used to float, a page with a title bar and a place of
// its own; now it is a full-height panel just inside the docked bar. TasksPanel places it and reserves its strip; this
// opens and closes it (Show, Hide, Toggle), keeps AppState.TasksPanel (open or not, and the width) in step with every
// open, close and grip drag, and hands the window the edge it docks on, for its grip. The bar's "All tasks" line
// toggles it, `tasks-window show|hide` shows or hides it, and the × and Alt+F4 close it. AppState.TasksWindow, the
// floating window's place, is never read or written any more (old files still load).
//
// WHAT IT SHOWS. Every task, grouped as the bar groups them (Task 12, Ruling 28): the open ones by default, Waiting on
// you first, then Covey's quadrants I to IV under captions in his words, each in Petre's own order (TaskViews.Grouped);
// a status filter keeps the quadrants and shows that status alone in each; the closed ones only under "Closed", the
// latest closed first. Each line has the important and urgent toggles (SetFlag) and drags to reorder (Place), as on
// the bar. A workspace filter narrows any of them to one workspace or to none. Each line carries its title, the
// question or status line, its sessions (live or ended), its workspace and its comment count; a line's arrow opens its
// thread. The window opens onto this board whenever it was hidden (filters reset, threads closed, no text box
// focused): the first version opened onto an entry form and Petre did not like it (spec, "Anti-goals"). It is a page
// of its own (Petre: "can i have a separate page for all tasks?"), so an open window asked again only comes forward.
//
// WHAT A CLICK DOES. Each action is one method here, calling the same TaskService method the bar and the control pipe
// call, so a change from the window obeys the rules a click on the bar or a `deskbar.cmd task` does, and every view
// redraws from TaskService.Changed. A refusal shows on the window's problem line until the next action works.
//   Go            a line's click: through `goTo`. The panel stays open through the switch: it is pinned to every
//                 desktop, so it is on the one switched to as well. The App points goTo at the bar's own GoToTask path: the task's workspace, then its
//                 Claude session's window (ClaudeTaskActions.Go, Task 9; TaskViews.SessionToGoTo names the session). A
//                 note on no workspace has nowhere to go, so its click opens its thread instead.
//   Close         at once through TaskService.Close (only Petre closes, and this is his click), with the bar's undo
//                 window: the line stays in its place for six seconds, struck through, with Undo (Ruling 10), and
//                 longer while Petre is still at the panel: until it goes idle or hides (task af38579b, UndoWindowOver).
//   Undo          exactly undo (Ruling 31): the status it had, its question if it waited on Petre, its place and the
//                 selection (TaskBoard.UndoClose).
//   Reopen        a closed task under the Closed filter: TaskService.Reopen.
//   SetStatus     Backlog, In progress, Waiting on you or Done by hand. Closed is refused there (Close is the way).
//   Rename, MoveTo, Delete, AddNote, Comment (as Petre, no session; shown as "you").
//   StartClaude   "Start Claude on this", from the line's menu and the thread's button: through `startClaude`, the App's
//                 ClaudeTaskActions.Offer (asks first on a task with a running session, then the folder and the start,
//                 a background one with no terminal since task 4bbdcaf7).
//   OpenSession   the thread's Open on one of its sessions: through `openSession` (ClaudeTaskActions.OpenSession), what
//                 going to that session does. Task 9 of docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md.
//
// THE THREAD'S SESSIONS (Task 9, spec "Task history"). An open thread lists the task's sessions, newest first, each with
// when it joined and whether it is working, idle, ended or expired (`sessionsOf`, the App's ClaudeTaskActions.SessionsOf
// over the latest `claude agents --json`), with Open on each but an expired one. The button that starts a new one is in
// the row at the thread's top, and only where Open Claude is not (TasksWindow.ThreadActions, task 5e02e99f). Only an
// open thread's list is made, since an ended session's state needs its transcript looked up on disk;
// `sessionsChanged` (each new list) redraws, and the window redraws only when a state it shows changed.
//
// WHEN IT REDRAWS. On every TaskService.Changed and WorkspaceManager.StateChanged while the window is open (a workspace
// renamed or recoloured changes the chips), and after each of its own actions. The window compares what it would
// draw with what it drew and redraws nothing when they match, and it waits while one of its menus is open, a rename
// is under way or a press is in flight (TasksWindow.MustWait): the bar's #77 lesson about redrawing under an open
// menu, applied to this window's own refresh.
//
// GOALS (goals plan, Task 6; docs/superpowers/specs/2026-11-22-goals-planner-design.md, "Linking a task to a goal
// elsewhere"). With a GoalService, a line's More menu gains "Goal" (None, then this month's and this week's OPEN goals,
// the task's own goal checked), which links through GoalService.LinkTask (SetGoal), the one place a task is linked; a
// refusal (a goal done meanwhile) shows on the problem line. The toolbar gains a goal filter beside the workspace one:
// all goals, no goal (a dangling link counts as no goal), or one goal (a monthly goal also shows its weekly goals'
// tasks), applied to the board BEFORE the groups, the Matrix and the chips' counts are made (TaskGoalFilter.Narrow),
// so every view and every count agrees with it. Ruling G1: both appear only while at least one goal exists, so a copy
// with no goals looks exactly as before. A filter whose goal no longer exists falls back to every goal (review M7),
// rather than showing an empty list under a filter nobody can see. The window redraws on GoalService.Changed too, since
// the filter's label and choices show goal titles.
//
// SEARCH AND CLAUDE WORKING (docs/superpowers/specs/2026-11-23-tasks-panel-design.md, "The new filters"; plan
// 2026-11-23-tasks-panel, Task 7). The panel's search box (TaskSearch: case-insensitive, every typed word must match, in
// the title, or with the "Text" tick on (task b1db5946) also the status line, the question, the description or a comment) and its "Claude working N" chip (ClaudeWorking: only tasks with a live
// session) narrow the board right after the goal filter, so, like it, BEFORE the groups, the Matrix's cells and every
// chip's count are made: what a chip says is always what it would show. The Claude working chip's own count is taken on
// the board narrowed by every OTHER filter (goal, search, and the status, workspace and assignee filters the chips
// apply), so it too says how many it would show. The search is not saved and starts over on a fresh open. Claude working
// is KEPT across opens and restarts, as the "Current workspace" checkbox is (task 93fa0b9b, 2026-11-25, Petre: "i also
// want a filter on claude working on tasks at the top, just like with current workspace"; AppState.TasksPanel.ClaudeWorking).
// WORKING OR IDLE (task 10b49554, 2026-11-26, Petre picked option B of the mockup). The chip became a three-way switch,
// "Claude N | working N | idle N" (ClaudeSessionFilter, saved as AppState.TasksPanel.ClaudeFilter): every task with a live
// session, only those with a session working right now, or only those whose sessions are idle. Each part counts what it
// would show, as the chip did. "Working" is the App's ClaudeActivity (busy with the turn in flight, held through one quiet
// poll), read through `workingOf`, the same count the session halos wear; the Claude working block draws its idle tasks
// in a ClaudeIdle group under a divider by the same test (TaskViews.Grouped's `busy`).
// Text that starts a task's id (task 6e4dc116, TaskSearch.Found) or names a pull request is a lookup instead: that task
// in whatever section it is in, closed included, past every filter, and in the List even when the Matrix is on, together
// with the tasks the words match under the filters (task 0870c5d3).
//
// THE PANEL'S WIDTH (spec "Lines at panel width" and "The Matrix"; plan 2026-11-23-tasks-panel, Task 8). The view says
// whether lines are slim (below 850 DIP) and whether the Matrix is allowed (from 780), both from the width the panel
// docked at (TasksPanel.DockedWidth; View has why that one), and shows the Matrix only when the setting asks for it AND
// it is allowed. That width changes only when the panel docks (the grip's drag end, another screen, a scale change),
// whose pulse makes the view again, so every line redraws once then and never during a drag.
public sealed partial class TasksBoard : IDisposable
{
    // How long a line just closed stays, struck through with Undo: the bar's own window, so the two agree.
    static readonly TimeSpan UndoWindow = FloatingBar.UndoWindow;

    // The chips' order, the open view's group order with Open first and Closed last, then Open and closed, which is both,
    // and the two out-of-view ones that show only while they hold something.
    static readonly IReadOnlyList<TaskFilter> FilterOrder =
        [TaskFilter.Open, TaskFilter.WaitingOnYou, TaskFilter.Done, TaskFilter.InProgress, TaskFilter.Backlog, TaskFilter.Closed, TaskFilter.OpenAndClosed,
            TaskFilter.Snoozed, TaskFilter.WaitingOnOthers];

    readonly TasksWindow window;
    readonly TasksPanel panel;
    readonly TaskService tasks;
    readonly WorkspaceManager manager;
    readonly Func<TaskItem, Result> goTo;
    readonly Func<Guid, Brush?> colourOf;
    readonly Func<nint, bool>? bringForward;
    readonly Func<TimeSpan, Action, IDisposable> undoTimer;
    readonly Func<DateTimeOffset> now;
    readonly TaskSelection selection;
    readonly GoalService? goals;
    readonly Func<TaskItem, IReadOnlyList<SessionView>> sessionsOf;
    // Where a session's transcript file is, none when it is gone (ClaudeSessions.TranscriptOf); null, no steps on the page.
    readonly Func<TaskSession, Maybe<string>>? transcriptOf;
    readonly Func<TaskItem, string, Result>? openSession;
    readonly Func<TaskItem, int> workingOf;
    readonly Func<TaskItem, bool> takingMessage;
    // Whether the task works by its sessions' subagents alone (Deskbar task a4094a85, ClaudeTaskActions.WorksThroughAgents).
    readonly Func<TaskItem, bool> throughAgents;
    // What an idle session of the task waits on, in words (Deskbar task a4094a85, ClaudeTaskActions.BackgroundWaitOf).
    readonly Func<TaskItem, string?> waitsInBackground;
    // What Deskbar is doing to a session of the task that cannot run yet (Deskbar task 05ff383d, ClaudeWakeStep).
    readonly Func<TaskItem, Maybe<ClaudeWakeStep>> wakeStepOf;
    // Whether a start of the task is in flight (task ef2b68c9; the App's ClaudeTaskActions.Starting): TaskRowView.Starting.
    readonly Func<TaskItem, bool> starting;
    // A start that went and whose first turn is not seen yet (Deskbar task 517b54c2, ClaudeSessions.AwaitsFirstTurn): the
    // Inbox keeps the task under Starting meanwhile, so a new task goes Starting, then Working now, and never drops out of
    // sight in between. Read by the Inbox only (InboxStarting), never by the Start button.
    readonly Func<TaskItem, bool> freshStart;
    readonly Func<bool> knowsActivity;
    // Whether Open Claude on a task can open anything (task 6a57f59b; the App's ClaudeTaskActions.CanOpen): TaskRowView.OpensSession.
    readonly Func<TaskItem, bool> opensSession;

    // Recurring tasks (task 0b78269e, spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md):
    //   pickFolder  the Start Claude folder pick (ClaudeTaskActions.PickFolder): the repeat's folder, when its words name none
    //   runNow      starts a recurring task's run at once (RecurringRunner.RunNow): "Wake now" on a task between runs
    // None for either: Repeat finds no folder, and Wake only ends the sleep.
    readonly Action<TaskItem, Action<string>>? pickFolder;
    readonly Func<Guid, Result>? runNow;
    // Whether Petre's own comment or Reevaluate goes ahead (task 7b445bda, Core's ReserveAsk): inside the usage reserve the
    // App asks him first (App.ReserveAsk.cs). None (the tests): it always goes.
    readonly Func<Guid, OwnWork, bool> goPastReserve;
    // What a line shows when he answered No to that question: nothing went.
    internal const string NotPastReserve = "Nothing done: usage is inside the reserve and you said no.";
    // "Stop Claude and close" (task 37cd7081): the App's ClaudeTaskActions.StopAndClose. None (the tests): the close alone.
    readonly Func<TaskItem, Result>? stopClaudeAndClose;
    // The Stop button (task e58a63c4): whether a task has a turn to stop, and the stop (the App's ClaudeTaskActions
    // .CanStopTurn and .StopTurn). None (the tests): no Stop button anywhere.
    readonly Func<TaskItem, bool> stopsClaude;
    readonly Func<TaskItem, Result>? stopClaude;

    // The mode line under a task page's comment box (task 423db406; ClaudeTaskActions.ModeOf and SwitchMode in the app).
    // None (the tests, a copy without Claude): no line.
    readonly Func<TaskItem, string, Maybe<SessionMode>, SessionModeView?>? sessionModeOf;
    readonly Func<TaskItem, string, SessionMode, Result>? switchMode;
    // The model's pill beside it and its menu (task 86347515; ClaudeTaskActions.ModelOf and SwitchModel in the app). None: no pill.
    readonly Func<TaskItem, string, Maybe<string>, SessionModelView?>? sessionModelOf;
    readonly Func<TaskItem, string, ModelChoice, Result>? switchModel;
    // "Start anyway" and "Hold" on a line's menu (task baf83d68): whether each applies (the App's ClaudeSessions.WaitsToGo
    // and .CanHold) and the act itself (ClaudeTaskActions.StartAnyway and .Hold, the twins of `task start <id> --anyway`
    // and `task hold <id>`). None (the tests): neither item.
    readonly Func<TaskItem, bool> startsAnyway;
    readonly Func<TaskItem, Result>? startAnyway;
    readonly Func<TaskItem, bool> holds;
    readonly Func<TaskItem, Result>? hold;
    // "Hold until the limits are back" beside Hold (task baf83d68, Petre's pick "a" on 2026-12-01): whether it applies
    // (ClaudeSessions.CanHold with untilLimits) and the act (ClaudeTaskActions.Hold with untilLimits, the twin of `task
    // hold <id> --until-limits`). None (the tests): no item.
    readonly Func<TaskItem, bool> holdsUntilLimits;
    // Opens one draw pass around View and RefreshTaskWindows (ClaudeSessions.DrawPass in the app, Deskbar task 2a1368dd):
    // what every row asks of the whole app, the usage pace above all, is worked out once per draw instead of once per row.
    readonly Func<IDisposable> drawPass;
    readonly Func<TaskItem, Result>? holdUntilLimits;
    // A session line's Compact and Clear (task 3cd6deba): the App's ClaudeTaskActions.CompactSession and ClearSession,
    // given the task and the session's id. None (the tests): no Compact or Clear buttons.
    readonly Func<TaskItem, string, Result>? compactSession;
    readonly Func<TaskItem, string, Result>? clearSession;
    // A session line's Phone (Deskbar task c1c2d155): the App's ClaudeTaskActions.RemoteControlOn. None (the tests): no button.
    readonly Func<TaskItem, string, Result>? remoteControlSession;
    // End and End all sessions (Deskbar-reports #32, mockup A): how many sessions End all sessions would end
    // (ClaudeTaskActions.Endable, for the menus' "End all sessions (N)") and the act (ClaudeTaskActions.EndSessions, a named
    // session or every one), the twin of `task end-sessions <id> [<session>]`. None (the tests): no End button, no item.
    readonly Func<TaskItem, int> endable;
    readonly Func<TaskItem, Maybe<string>, Result<int>>? endSessions;
    // "Restart on" (server-first placement PR 3b, the App's SessionMover): the machines the task's latest session can move to
    // now, read when a menu opens, and the move, the twin of `task restart <id> --on <where>`. None (the tests): no submenu.
    readonly Func<TaskItem, IReadOnlyList<MoveTarget>> restartTargets;
    readonly Func<TaskItem, string, Result<string>>? restartOn;
    readonly IDisposable subscriptions;

    // The lines closed in this window and still in their undo window: the status each had, and its timer.
    readonly Dictionary<Guid, PendingClose> pendingCloses = [];
    readonly HashSet<Guid> expanded = [];
    TaskFilter filter = TaskFilter.Open;
    TaskWorkspaceFilter where = TaskWorkspaceFilter.All;
    TaskGoalFilter goalFilter = TaskGoalFilter.All;
    // The toolbar's "Assigned" filter (Ruling 57); like the others it starts at "all" whenever the window opens.
    TaskAssigneeFilter assigneeFilter = TaskAssigneeFilter.All;
    // The search box's text and the "Claude working" chip (Task 7, see the header); both start over on a fresh open.
    TaskSearch search = TaskSearch.None;
    // The three-way Claude switch (task 10b49554), off by default, kept across opens (AppState.TasksPanel.ClaudeFilter).
    ClaudeSessionFilter claudeFilter;
    // The "Waiting for merge" chip (Deskbar task 4d890f8c), off by default, kept across opens (AppState.TasksPanel.WaitingForMergeOnly).
    bool waitingForMerge;
    // The server filter (Deskbar task 5602b339): only the tasks running on that paired server, from a click on its machine
    // chip on a line, a session or the bar (ShowOnServer). Not kept across opens: a fresh open and a bar kind clear it.
    // Since the machine chips (task 5602b339, option B) it can also be this PC: a Machine, not only a server's id.
    Maybe<Machine> hostFilter;
    // The person filter (Deskbar task 8de0db06, Core's PersonFilter): the GitHub login whose tasks alone are listed, from a
    // click on their chip in the Inbox's header. Not kept across opens, as the server filter is not. Read through PersonNow.
    Maybe<string> personFilter;
    // The person filter as it applies now: only while the Inbox shows, the one view that draws the chips. In the List or the
    // Matrix it would hide tasks with nothing on screen to say so or to turn it off.
    Maybe<string> PersonNow => InboxShown ? personFilter : Maybe<string>.None;
    // The tasks the server filter has admitted since it was last set (Deskbar task d077ef48, see the narrowing in the view):
    // only one of them is kept while selected. Reset whenever the filter names another machine or none.
    Maybe<Machine> hostAdmittedFor;
    System.Collections.Immutable.ImmutableHashSet<Guid> hostAdmitted = [];
    // A paired server's machine name by its id (TaskSession.Host), for the chips and the filter's own chip; none while
    // the name is not known (the App reads it from the link, or the saved pairing while the link is down).
    readonly Func<Guid, Maybe<string>> machineOf;
    // An answer button on a question Deskbar itself asked and acts on (Deskbar task 6841a606: the start-again question after
    // a hosted session's silent end, HostedStarts.AnswerStartAgain in the App): the task and the option's words; a value
    // when Deskbar took the click itself, none when the answer goes on as the person's comment. None given, always none.
    readonly Func<Guid, string, Maybe<Result>> deskbarAnswer;
    // The MCP servers' checkbox card under Deskbar's start question (Deskbar task 8495fd3e, McpQuestions in the App): the
    // servers a task's card offers (none: no card), and its "Start with the ticked" with the ticked names.
    readonly Func<Guid, IReadOnlyList<string>> mcpServers;
    readonly Func<Guid, IReadOnlyList<string>, Result> mcpPick;
    // The paired servers' ids, in the link's order, for the machine chips in the Inbox's workspace row: none, no chips.
    readonly Func<IReadOnlyList<Guid>> servers;
    // Whether the Stats view shows in place of the List or the Matrix (task 521d2b07, TasksWindow.Stats.cs). Not
    // remembered: a fresh open starts on the Inbox (the default, task 43a11881), or on the List or the Matrix, whichever
    // AppState.TasksMatrix says, once one of them was picked over it (TasksPanelState.Inbox).
    bool statsShown;
    // THE REFUSAL ON A TASK'S OWN LINE (task 41f08dba; Petre: "show error on the task, not at the top of the bar"). The
    // last action's refusal, when the action was on one task (Report's `task`): that task and the words. Its line draws
    // them under its title (TaskRowView.Problem) and its window on its problem line, where the panel's problem line at the
    // top was easy to miss and did not say which line it meant. Null when the last action worked, was on no task, or the
    // refusal went to the panel's top line because the task has no line on show there (see Report).
    (Guid Task, string Text)? lineProblem;
    // Set by Shutdown, which runs once (see there).
    bool shutDown;

    // The actions handed to the panel, handed to every task window as well: a click in either is the same method here.
    readonly TasksWindowActions actions;

    // THE TASK WINDOWS (task dca4ebeb, "a separate view that will open a task in, especially for longer tasks"), one per
    // task, by task id. A task already open in one is brought forward rather than opened twice. Each window says when it
    // closes (Leaving), and leaves this map then. See OpenWindow.
    readonly Dictionary<Guid, TaskDetailWindow> taskWindows = [];

    /// <summary>
    /// Makes a task window. The tests hand one of their own; the app's is a plain TaskDetailWindow, whose pictures and
    /// links behave as the panel's do.
    /// </summary>
    internal Func<TaskDetailWindow> NewTaskWindow { get; init; } = () => new TaskDetailWindow();

    // THE NEW-TASK WINDOW ("+ New", "+ Add", Shift+N; AddTaskWindow), one at a time: a second open brings the open one
    // forward. What a close left written in it (AddTaskDraft), kept for this run of the app only, and the size it had.
    AddTaskWindow? addTaskWindow;
    AddTaskDraft? addDraft;
    Size? addTaskSize;

    // Whether a restart now would throw away something written here: the new-task window open, or the draft a close left,
    // which lives for this run of the app only. An update installing by itself waits while this is true (App.RestartIfAway).
    internal bool HoldsUnsavedWork => addTaskWindow is not null || addDraft is not null;

    /// <summary>For the tests: the new-task window while it is open.</summary>
    internal AddTaskWindow? AddTaskWindowShown => addTaskWindow;

    /// <summary>
    /// The panel's N: the keyboard to the bar's "Add to deskbar…" box (FloatingBar.TypeNewTask), set by the App. False, or
    /// none, when the bar has no box on show; the panel then opens the new-task window.
    /// </summary>
    internal Func<bool>? TypeInBar { get; init; }

    /// <summary>
    /// Whether a folder exists (task 0b78269e, final review, item 4): SetRepeat keeps a repeat's folder only while it does.
    /// The disk's answer in the app; the tests hand their own, since their folders are made-up paths.
    /// </summary>
    internal Func<string, bool> FolderExists { get; init; } = System.IO.Directory.Exists;

    /// <summary>
    /// Brings a task window to Petre by its handle, with the task's workspace (Deskbar task 6fd73502): the App moves the
    /// window onto that workspace's desktop when it is elsewhere, switches there, then raises and activates it through an
    /// activator (a `deskbar.cmd task open` typed in a terminal carries no right to the foreground). A task on no
    /// workspace, or on one whose desktop cannot be found, comes to the desktop in front instead, as every task window did
    /// before. None (the tests): the window activates itself where it is.
    /// </summary>
    internal Action<nint, Maybe<Guid>>? BringTaskWindowForward { get; init; }

    /// <summary>
    /// <see cref="BringTaskWindowForward"/> without the activation, for <see cref="OpenWindow"/> with activate: false
    /// (Deskbar task 2d3ccb8d, an add box's start): the App moves the window onto its task's workspace (the desktop in
    /// front for a task on none) and raises it to the top there, but never switches desktops and leaves the keyboard where
    /// it is (task 7b17a573: "don't even take me away from my current thread"). None (the tests): the window shows itself
    /// where it is, unminimized, without activating (TaskDetailWindow.ShowHere).
    /// </summary>
    internal Action<nint, Maybe<Guid>>? ShowTaskWindowHere { get; init; }

    // NO SWITCH BEFORE A NEW WINDOW'S FIRST SHOW (Deskbar task 610dfa99, "opening a task does open it in a separate
    // window but doesn't always follow it"). There used to be a seam here, GoToTaskWorkspace, that switched to the task's
    // workspace after the new window's handle was made and before its first show, so the window would appear there. The
    // trace says it never did: in all 36 such opens in Petre's trace log (read 2026-12-03) the window still came up on
    // the desktop he had clicked from and had to be moved. The likely reason is that the shell gives a window its desktop
    // when the handle is made, which was before the switch; that is read from the trace, not probed. Worse, the switch had armed the arrival to activate that window
    // (WorkspaceManager.SwitchInto), and activating it while it was still on the old desktop sent Windows straight back
    // there: 25 of the 36 ended on the old desktop with the window gone to its workspace. A new window now opens on the
    // desktop in front like any other, and BringTaskWindowForward waits for the shell to place it, moves it, and only
    // then switches with it, the path a window already open has always taken.

    /// <summary>
    /// Puts a task window reopened at start back on the workspace it was left on (Deskbar task de17bc89, RestoreWindows):
    /// the App moves it onto that workspace's desktop once the shell has placed it, and does nothing else: no switch, no
    /// activation and no extra raise, since a start must not take the keyboard. (A window first shown without activation
    /// still lands on top of the desktop in front, as any new window does; only the quiet open's second raise is left
    /// out.) A workspace with no live desktop sends it to the desktop in front. None (the tests): it stays where it opened.
    /// </summary>
    internal Action<nint, Maybe<Guid>>? PutTaskWindowBack { get; init; }

    /// <summary>
    /// The workspace whose desktop a task window is on now (Deskbar task de17bc89), saved with the window so a start puts
    /// it back there. None for an unnamed desktop or a window the shell has not placed yet. None (the tests): never known.
    /// </summary>
    internal Func<nint, Maybe<Guid>>? WorkspaceOfWindow { get; init; }

    /// <summary>
    /// Whether the window lives on a workspace the tiler acts on (task 4c746a42: a task window tiles like any app's
    /// window). A task window there does not save its place, since the grid chose it, even while it is minimized or
    /// maximized and so off the grid. The app asks the window's workspace; the tests and a copy with no tiling: never.
    /// </summary>
    internal Func<nint, bool> OnTiledWorkspace { get; init; } = _ => false;

    /// <summary>
    /// Opens the manager session (the bar's Manager button, ManagerActions.Open): the manager line's click (task 61e4d143).
    /// None (the tests, a copy without Claude sessions): the panel draws no manager line, as there is nothing to open.
    /// </summary>
    internal Func<Result>? OpenManager { get; init; }

    // THE ASSISTANT SHOWN ON THE MANAGER PAGE (step 2 of the project assistant design; App.Assistants.cs): its day record,
    // for the page's messages and the redraw key. None while no assistant has been opened.
    internal Func<ManagerRecord?>? ShownManager { get; init; }

    // Deskbar task e9aff00f: the shown assistant's merge loop cards that no record holds yet (ManagerActions.PendingPosts).
    internal Func<IReadOnlyList<ManagerMessage>>? ShownPending { get; init; }
    // A board with no assistant host wired (a test rig) shows the single manager's record, as before step 2.
    ManagerRecord? ShownRecord => ShownManager is { } shown ? shown() : manager.State.Manager;

    // A project's assistant opened from its line (the Assistant action), and "What else do I need to do here" asked of it
    // (App.OpenAssistant, App.AskAssistant). A refusal is said in a message box, as the Manager button said its own.
    internal Func<Guid, Result>? OpenAssistant { get; init; }
    internal Func<Guid, Result>? AskAssistant { get; init; }

    // Deskbar task e9aff00f: the project line's Merge loop (App.MergeLoop: the assistant's page with Deskbar's card), and
    // Run here on that page (App.RunOnAssistant: the run on the page, its reply to the assistant shown).
    internal Func<Guid, Result>? MergeLoop { get; init; }
    internal Func<CommandToRun, Result>? RunOnAssistant { get; init; }

    // The shown assistant's name for the page's title ("Gepha assistant"); none before one is opened.
    internal Func<string?>? ShownName { get; init; }

    // THE MANAGER'S PAGE (task 6c4c067f; spec docs/superpowers/specs/2026-11-28-manager-inbox-page-design.md). Set by the
    // App beside OpenManager; none (the tests of other things, a copy without Claude sessions) and the page has no box, no
    // terminal item and no chat.

    /// <summary>A message from the manager's page (ManagerActions.Send), with the task that was open as it was opened.</summary>
    internal Func<string, Maybe<TaskItem>, Result>? SendToManager { get; init; }

    /// <summary>The page's Claude button (Open Claude, task d04cf9f0): the manager's terminal window, as the button opened it before (ManagerActions.Open).</summary>
    internal Func<Result>? OpenManagerTerminal { get; init; }

    /// <summary>The manager's transcript for its page: today's stored manager, its folder, running or not. UI thread, cheap.</summary>
    internal Func<ChatSource>? ManagerChat { get; init; }

    /// <summary>
    /// The server the task's session is restarting on and has not started on yet (HostedStarts.ResumeTarget): while the
    /// session names that server, the task page's last line says it is moving there, not that it ran there
    /// (ChatSource.Moving, Deskbar task 2c5aea16). None: no restart waits, or a copy with no remote link.
    /// </summary>
    internal Func<Guid, Maybe<Guid>>? MoveTarget { get; init; }

    /// <summary>
    /// Why the task's moving session has not started on its target yet: the last refusal's words while the restart still
    /// waits (HostedStarts.ResumeRefusal), for the page's last line (ChatSource.MoveRefusal, Deskbar task 2c5aea16).
    /// </summary>
    internal Func<Guid, Maybe<string>>? MoveRefusal { get; init; }

    /// <summary>The manager page's Compact (task 3cd6deba, ManagerActions.Compact). None: no Compact button on the page.</summary>
    internal Func<Result>? CompactManager { get; init; }

    /// <summary>The manager page's Clear (task 3cd6deba, ManagerActions.Clear). None: no Clear button on the page.</summary>
    internal Func<Result>? ClearManager { get; init; }

    /// <summary>The manager page's Inspect (task 9a61011a, ManagerActions.Inspect). None: no Inspect button on the page.</summary>
    internal Func<Result>? InspectManager { get; init; }

    /// <summary>
    /// What finally opens a link once OpenLink has gone to the task's workspace. The App gives WorkspaceManager.OpenLinkHere
    /// (Deskbar task 18f7e775): a new browser window when the desktop in front has none of the browser's, else
    /// MarkdownBlocks.Open, the default browser for a web address and FileLink's plan for a file. MarkdownBlocks.Open is
    /// the default here. The tests replace it, so a run never starts a browser.
    /// </summary>
    internal Action<Uri> OpenUri { get; init; } = MarkdownBlocks.Open;

    /// <summary>
    /// What opens a link in a new workspace of its own (Deskbar task 05724df6): given the name for the workspace (the
    /// task's title), the window to move in beside the link (None when there is none to move) and the address, the App
    /// asks WorkspaceManager.OpenLinkInNewWorkspace with the default browser and the program starter. None (the tests
    /// that do not ask about it): the button reports that it cannot.
    /// </summary>
    internal Func<string, Maybe<WindowHandle>, Uri, Result>? OpenInOwnWorkspace { get; init; }

    /// <summary>
    /// What makes the workspace of "Open in a new workspace" (Deskbar task fdbc8832, OpenInNewWorkspace): given the task's
    /// title, the App's WorkspaceManager.NewThrowawayBesideCurrent, answering the new workspace's id. None (the tests that
    /// do not ask about it, a mode without workspaces): the button reports that it cannot.
    /// </summary>
    internal Func<string, Result<Guid>>? NewThrowawayWorkspace { get; init; }

    /// <summary>
    /// What a command's Run button does (Deskbar task 5b367f87): given the task's id and the command, the App's
    /// ClaudeTaskActions.RunCommand opens the terminal and answers with the run's end, the reply its output makes. None
    /// (the tests that do not ask about it): commands have no button.
    /// </summary>
    internal Func<Guid, CommandToRun, Result<IObservable<string>>>? RunCommandIn { get; init; }

    /// <summary>The Run button's hover text for a command on a task (ClaudeTaskActions.DescribeRun): shell, folder, where the output goes.</summary>
    internal Func<Guid, CommandToRun, string>? DescribeRun { get; init; }

    // What Undo gives back (Ruling 31): the status, the question of a task that waited on Petre, the selection, and the
    // thread when it was open (task 44605767: a close folds it, see Close).
    sealed record PendingClose(TaskStatus Was, IDisposable Timer)
    {
        public Maybe<string> Question { get; init; } = Maybe<string>.None;

        // The Done subtasks the close takes along (TaskBoard.CarriedSubtasks, task a718f630), as they were: Undo's too.
        public IReadOnlyList<TaskItem> Carried { get; init; } = [];

        public bool Selected { get; init; }

        public bool Expanded { get; init; }

        // The six seconds are over but Petre was still at the panel, so the line stays, struck through with Undo, until
        // he leaves it alone or hides it (task af38579b, see UndoWindowOver).
        public bool Over { get; init; }
    }

    //   panel         the panel's app bar and place (TasksPanel), built on the same window by the App, or by the tests
    //                 with every seam faked; this shows and hides it and hands it the width
    //   goTo          where a line's click goes (see the header)
    //   colourOf      a workspace's lane colour, the one its row on the bar wears; none for a workspace without one
    //   bringForward  brings the window to Petre by its handle: the App raises it and then activates it (Arrive),
    //                 through an activator, because a `deskbar.cmd tasks-window show` typed in a terminal carries no
    //                 right to take the foreground. It answers whether it activated the window: not when the panel is
    //                 off the desktop in front (a failed pin), and then the keyboard is left alone too (Arrived). The
    //                 window itself never activates while this is set (see Show)
    //   undoTimer     runs `then` once after the undo window unless disposed first; a dispatcher timer by default, a
    //                 seam so the tests move time by hand
    //   now           the clock a comment's time is told against ("11:42" today, a date before)
    //   goals         the goal service, for the "Goal" menu and the goal filter (see the header); none, no goals UI
    //   sessionsOf    a task's sessions as its thread lists them (see the header); by default the hooks' word alone,
    //                 every transcript taken as there (TaskViews.SessionList with no list)
    //   startClaude   "Start Claude on this" (see the header); none, neither the menu item nor the button shows
    //   openSession   a session's Open (see the header); none, no Open buttons
    //   sessionsChanged  pulses when the sessions' states may have changed, to redraw an open thread
    //   workingOf     how many of a task's live sessions Claude is busy in now (Task 8; the App's ClaudeTaskActions
    //                 .WorkingCount over the latest `claude agents --json`); their squares wear a halo. None, 0 for all.
    //                 A new list pulses sessionsChanged, so a line redraws when only this count moved. Since task 10b49554
    //                 it also splits the Claude working block into working, then idle (Busy)
    //   knowsActivity whether workingOf has a list to go by (task 10b49554, ClaudeTaskActions.KnowsActivity). While it
    //                 has none the block stays whole, as before the split, rather than showing every task idle.
    //                 None: known exactly when workingOf was given
    //   takingMessage whether Deskbar is taking a message to one of the task's sessions now (task 573d3323,
    //                 ClaudeTaskActions.TakingMessage): Busy says yes for it, so a Done task's mark shows Claude working
    //                 while its ended session is compacted and resumed. None: never
    //   opensSession  whether Open Claude on a task can open anything (task 6a57f59b, ClaudeTaskActions.CanOpen): the line's
    //                 Claude icon, its menu and its thread offer Open Claude only then, else Start Claude on this. None:
    //                 judged on sessionsOf, the thread's own rule (TaskRowView.HasSessionIn)
    //   starting      whether a start of the task is in flight (task ef2b68c9, ClaudeTaskActions.Starting): the task's
    //                 window and line leave Start Claude on this out meanwhile (TaskRowView.Starting). None: never
    // Internal because TasksPanel is: only the App and the tests build a board.
    internal TasksBoard(TasksWindow window, TasksPanel panel, TaskService tasks, WorkspaceManager manager, Func<TaskItem, Result> goTo,
        Func<Guid, Brush?>? colourOf = null, Func<nint, bool>? bringForward = null, Func<TimeSpan, Action, IDisposable>? undoTimer = null,
        Func<DateTimeOffset>? now = null, TaskSelection? selection = null, GoalService? goals = null,
        Func<TaskItem, IReadOnlyList<SessionView>>? sessionsOf = null, Action<Guid>? startClaude = null,
        Func<TaskItem, string, Result>? openSession = null, IObservable<System.Reactive.Unit>? sessionsChanged = null,
        Func<TaskItem, int>? workingOf = null, Func<TaskItem, Result>? stopClaudeAndClose = null, Func<bool>? knowsActivity = null,
        Func<TaskItem, bool>? opensSession = null,
        Action<TaskItem, Action<string>>? pickFolder = null, Func<Guid, Result>? runNow = null,
        Func<Guid, Task<IReadOnlyList<SkillChoice>>>? taskSkills = null,
        Func<Guid, Task<IReadOnlyList<SkillChoice>>>? taskMentions = null,
        Func<TaskSession, Maybe<string>>? transcriptOf = null, Action<Guid>? startClaudeInBackground = null,
        Func<TaskItem, bool>? stopsClaude = null, Func<TaskItem, Result>? stopClaude = null,
        Func<TaskItem, string, Result>? compactSession = null, Func<TaskItem, string, Result>? clearSession = null,
        Func<TaskItem, string, Result>? remoteControlSession = null,
        Func<TaskItem, bool>? startsAnyway = null, Func<TaskItem, Result>? startAnyway = null,
        Func<TaskItem, bool>? holds = null, Func<TaskItem, Result>? hold = null, Func<TaskItem, bool>? takingMessage = null,
        Func<TaskItem, bool>? starting = null, Func<TaskItem, bool>? freshStart = null,
        Func<Guid, OwnWork, bool>? goPastReserve = null,
        Func<TaskItem, Maybe<ClaudeWakeStep>>? wakeStepOf = null,
        Func<TaskItem, bool>? holdsUntilLimits = null, Func<TaskItem, Result>? holdUntilLimits = null,
        Action<Guid>? startWhenRoom = null,
        Func<TaskItem, int>? endable = null, Func<TaskItem, Maybe<string>, Result<int>>? endSessions = null,
        Func<TaskItem, string, Maybe<SessionMode>, SessionModeView?>? sessionModeOf = null,
        Func<TaskItem, string, SessionMode, Result>? switchMode = null,
        Func<TaskItem, string, Maybe<string>, SessionModelView?>? sessionModelOf = null,
        Func<TaskItem, string, ModelChoice, Result>? switchModel = null,
        Func<Guid, Task<Result>>? startSortOut = null,
        Func<Guid, Maybe<string>>? machineOf = null, Func<IReadOnlyList<Guid>>? servers = null,
        Func<TaskItem, IReadOnlyList<MoveTarget>>? restartTargets = null, Func<TaskItem, string, Result<string>>? restartOn = null,
        Func<Guid, string, Maybe<Result>>? deskbarAnswer = null,
        Func<IReadOnlyList<Core.Remote.ServerLink>>? pairedServers = null,
        Func<Maybe<Guid>, bool>? claudeStartsOn = null, Func<TaskItem, bool>? throughAgents = null,
        Func<TaskItem, string?>? waitsInBackground = null,
        Func<Guid, IReadOnlyList<string>>? mcpServers = null, Func<Guid, IReadOnlyList<string>, Result>? mcpPick = null,
        Func<IDisposable>? drawPass = null, Action<Action>? redrawLater = null)
    {
        this.drawPass = drawPass ?? (() => Disposable.Empty);
        // The coalesced redraw's queue (TasksBoard.Coalesce.cs); none in the tests, which then draw at once.
        this.redrawLater = redrawLater;
        this.mcpServers = mcpServers ?? (_ => []);
        this.mcpPick = mcpPick ?? ((_, _) => Result.Failure("Deskbar cannot answer this question from here."));
        this.throughAgents = throughAgents ?? (_ => false);
        this.waitsInBackground = waitsInBackground ?? (_ => null);
        this.deskbarAnswer = deskbarAnswer ?? ((_, _) => Maybe<Result>.None);
        // "Start on" (server-first placement PR 4, TasksBoard.StartOn.cs): the paired servers its list is made from.
        this.pairedServers = pairedServers;
        this.restartTargets = restartOn is null ? _ => [] : restartTargets ?? (_ => []);
        this.restartOn = restartOn;
        this.machineOf = machineOf ?? (_ => Maybe<string>.None);
        this.servers = servers ?? (() => []);
        this.sessionModeOf = sessionModeOf;
        this.switchMode = switchMode;
        this.sessionModelOf = sessionModelOf;
        this.switchModel = switchModel;
        this.endSessions = endSessions;
        this.endable = endSessions is null ? _ => 0 : endable ?? (_ => 0);
        this.goPastReserve = goPastReserve ?? ((_, _) => true);
        this.holdUntilLimits = holdUntilLimits;
        this.holdsUntilLimits = holdUntilLimits is null ? _ => false : holdsUntilLimits ?? (_ => false);
        this.takingMessage = takingMessage ?? (_ => false);
        this.wakeStepOf = wakeStepOf ?? (_ => Maybe<ClaudeWakeStep>.None);
        this.starting = starting ?? (_ => false);
        this.freshStart = freshStart ?? (_ => false);
        this.startAnyway = startAnyway;
        this.startsAnyway = startAnyway is null ? _ => false : startsAnyway ?? (_ => false);
        this.hold = hold;
        this.holds = hold is null ? _ => false : holds ?? (_ => false);
        this.compactSession = compactSession;
        this.clearSession = clearSession;
        this.remoteControlSession = remoteControlSession;
        this.stopClaude = stopClaude;
        this.stopsClaude = stopClaude is null ? _ => false : stopsClaude ?? (_ => true);
        this.pickFolder = pickFolder;
        this.runNow = runNow;
        this.transcriptOf = transcriptOf;
        this.workingOf = workingOf ?? (_ => 0);
        this.knowsActivity = knowsActivity ?? (workingOf is null ? () => false : () => true);
        this.stopClaudeAndClose = stopClaudeAndClose;
        this.goals = goals;
        this.sessionsOf = sessionsOf ?? (task => TaskViews.SessionList(task, Maybe<IReadOnlyCollection<ClaudeAgent>>.None, _ => true));
        this.opensSession = opensSession ?? (task => TaskRowView.HasSessionIn(this.sessionsOf(task)));
        this.openSession = openSession;
        this.window = window;
        this.panel = panel;
        this.tasks = tasks;
        this.manager = manager;
        this.goTo = goTo;
        this.colourOf = colourOf ?? (_ => null);
        this.bringForward = bringForward;
        this.undoTimer = undoTimer ?? FloatingBar.DispatcherUndoTimer;
        this.now = now ?? (() => DateTimeOffset.Now);
        // The task Petre picked (ruling 21), the bar's own object in the App, so a pick in either view shows in both.
        this.selection = selection ?? new TaskSelection();

        window.Actions = actions = new TasksWindowActions(
            Go: id => Go(id),
            Pick: id => Pick(id),
            ToggleThread: ToggleThread,
            Close: id => Close(id),
            Undo: id => Undo(id),
            Reopen: id => Reopen(id),
            SetStatus: (id, status) => SetStatus(id, status),
            Rename: (id, title) => Rename(id, title).IsSuccess,
            Edit: (id, title, description) => Edit(id, title, description).IsSuccess,
            EditComment: (comment, markdown) => EditComment(comment, markdown).IsSuccess,
            SettleComment: (comment, settle) => SettleComment(comment, settle),
            MoveTo: (id, workspace) => MoveTo(id, workspace),
            Delete: id => Delete(id),
            Comment: (id, markdown) => Comment(id, markdown).IsSuccess,
            AddNote: (title, workspace, quadrant, describe) => AddNote(title, workspace, quadrant, describe: describe),
            SetFlag: (id, flag, on) => SetFlag(id, flag, on),
            Place: (id, quadrant, place) => Place(id, quadrant, place),
            // List or Matrix also leaves the Stats view. SetTasksMatrix pulses only when the setting changes, so the
            // view is drawn here as well: "List" pressed on Stats while the List is already the setting must still show it.
            ShowMatrix: on =>
            {
                // Another view: the lines he closed in the one he leaves go (task 0469ea9b, TasksBoard.LineHold.cs). Only
                // on a real change of view: a press on the view already shown leaves them. The view DRAWN, not the setting:
                // a panel too narrow for the Matrix (or a search by id) draws the List under a Matrix setting (review).
                if (statsShown || PanelState.Inbox || (lastView?.Matrix ?? false) != on) EndPendingCloses();
                statsShown = false;
                LeaveInbox();
                Report(manager.SetTasksMatrix(on));
                Refresh();
            },
            Filter: Filter,
            FilterWorkspace: FilterWorkspace,
            ClosePanel: Hide,
            ResizePanel: ResizePanel,
            SetGoal: (id, goal) => SetGoal(id, goal),
            FilterGoal: FilterGoal,
            Assign: (id, who) => Assign(id, who),
            FilterAssignee: FilterAssignee,
            Search: Search,
            FilterClaude: FilterClaude)
        {
            StartClaude = startClaude,
            // "Start on" in the line menus (server-first placement PR 4, TasksBoard.StartOn.cs), the twin of
            // `task start <id> --on <where>`: none without the paired servers, and the menu's pick also needs a start.
            StartOnChoices = pairedServers is null ? null : StartOnChoices,
            StartOnOf = StartOnOf,
            StartOn = startClaude is null || pairedServers is null ? null : (id, word) => StartOn(id, word, startClaude),
            // Send now under a held comment of his (Deskbar task 3fa342e8).
            SendHeldNow = comment => SendHeldNow(comment),
            // A page's look at its Sent comments (Deskbar task a34f181d, TaskService.CheckRead).
            CheckRead = tasks.CheckRead,
            // "Start when there's room" (Deskbar task a535cefa): only beside a Start Claude on this, so never while Claude
            // cannot be started.
            StartWhenRoom = startClaude is null ? null : startWhenRoom,
            // A comment box's "/" list of Claude Code skills (task 29bdd158, SkillCompletion): none, no list.
            TaskSkills = taskSkills,
            TaskMentions = taskMentions,
            // The new-task window's "Add and start Claude" (task 3c40dec9, once the panel's add box's): none, as
            // StartClaude, while Claude cannot be started. Since task 7b17a573 it starts in the background
            // (`startClaudeInBackground`, no terminal; nothing opens, task bb7c200c) when the App gives that; the tests give
            // only `startClaude`.
            AddNoteAndStartClaude = (startClaudeInBackground ?? startClaude) is { } start
                ? (title, workspace, quadrant, describe, onThisPc) => AddNoteAndStartClaude(start, title, workspace, quadrant, describe, onThisPc)
                : null,
            // The new-task window's "On this PC" box (Deskbar task 9f8b98d0): offered only while a server is paired, since
            // with none every start is this PC's anyway (SessionPlacement.Place). Read at each paint, so a server paired or
            // unpaired while the window is open shows or hides it at the next one.
            StartHereOffered = pairedServers is null ? null : () => pairedServers() is { Count: > 0 },
            // A line menu's "Sort it out (again)": the same start on an existing task. Its failure is written to the task's
            // thread by the start itself (ClaudeTaskActions.SortOutRefused, and SortOutStartFailed, which also opens a
            // message box when Claude failed the start), so nothing waits on it here.
            SortOut = startSortOut is { } sortOutAgain ? id => sortOutAgain(id) : null,
            // Whether Claude can start on a new task on a workspace (the App's ClaudeTaskActions.EnterStartsClaude, as the
            // bar's add box asks it): where it says no, the new-task window only adds notes. None (the tests): it can
            // wherever AddNoteAndStartClaude is.
            ClaudeStartsOn = claudeStartsOn,
            // "+ New", "+ Add" and Shift+N: the new-task window (OpenAddTask).
            OpenNewTask = OpenAddTask,
            // N: the keyboard to the bar's own add box, read when pressed, since the App sets TypeInBar after this
            // constructor. False when the bar has no box on show, and the panel opens the new-task window instead.
            TypeInBar = () => TypeInBar?.Invoke() ?? false,
            // The manager line's click (task 61e4d143): the Manager button's own click, read when it happens, since the
            // App sets OpenManager after this constructor. A refusal shows on the problem line like any other.
            OpenManager = () => Report(OpenManager?.Invoke() ?? Result.Failure("The manager is not available.")),
            // The manager's page (task 6c4c067f): its box, its Claude button and the user's messages it draws. Read when
            // they happen, as OpenManager is, since the App sets them after this constructor.
            // From the docked manager (task 71aae045) `from` is null, and the task open in the tasks panel's Inbox is named.
            SendToManager = (text, from) => ReportManager(SendToManager?.Invoke(text,
                TaskForManager(from)) ?? Result.Failure("The manager is not available.")),
            // The Claude button (once "Open in terminal") swaps the docked page for the terminal, which docks in the same slot (task 71aae045). The page
            // closes only once the terminal is on its way (review finding): a refusal leaves it open with the reason on it.
            OpenManagerTerminal = () => ReportManager(OpenManagerTerminal?.Invoke() ?? Result.Failure("The manager is not available."))
                .Tap(HideManager),
            // Today's only (Deskbar task 76925d6c, ManagerSession.TodaysMessages): the day before's record must not fill a new day's page.
            // Deskbar task e9aff00f: with the shown assistant's cards no record holds yet (ManagerActions.PendingPosts).
            ManagerMessages = () => MessagesOf(ShownRecord, ShownPending?.Invoke() ?? []),
            // The two menus a close can open in its place. A menu that a task window's close opened comes back here, and
            // closes that window too once the task is closed (AfterWindowMenu, see CLOSE IN A TASK WINDOW).
            StopClaudeAndClose = id => AfterWindowMenu(id, Close(id, stopClaude: true)),
            CloseAnyway = id => AfterWindowMenu(id, Close(id, anyway: true)),
            OpenSession = openSession is null ? null : (id, session) => OpenSession(id, session),
            // A session line's Compact and Clear (task 3cd6deba): a refusal (Claude working, a terminal session) shows on
            // the task's line; how it went lands in the thread.
            CompactSession = compactSession is null ? null : (id, session) => SessionStep(id, session, compactSession),
            ClearSession = clearSession is null ? null : (id, session) => SessionStep(id, session, clearSession),
            // Phone (Deskbar task c1c2d155): Remote Control turned on in the session; a refusal shows on the task's line, the
            // link or why not lands in the thread.
            RemoteControlSession = remoteControlSession is null ? null : (id, session) => SessionStep(id, session, remoteControlSession),
            // A session line's End and the menus' "End all sessions (N)" (Deskbar-reports #32): a refusal (nothing to end,
            // no such session) shows on the task's line, as Compact's and Clear's do; each end's outcome lands in the thread.
            EndSessions = endSessions is null ? null : (id, session) => Report(tasks.Board.Tasks.TryFirst(t => t.Id == id)
                .ToResult($"No task with id {id}").Bind(task => (Result)endSessions(task, session)), id),
            // "Restart on" (PR 3b): the targets when a menu opens, and the move; a refusal shows on the task's line, the
            // move's steps and outcome land in the thread.
            RestartTargets = restartOn is null ? null : id => tasks.Board.Tasks.TryFirst(t => t.Id == id).Map(restartTargets).GetValueOrDefault([]),
            RestartOn = restartOn is null ? null : (id, where) => Report(tasks.Board.Tasks.TryFirst(t => t.Id == id)
                .ToResult($"No task with id {id}").Bind(task => (Result)restartOn(task, where)), id),
            // The manager page's Compact and Clear (task 3cd6deba), read when pressed, as OpenManagerTerminal is, since the
            // App sets them after this constructor. A refusal shows on the page.
            CompactManager = () => ReportManager(CompactManager?.Invoke() ?? Result.Failure("The manager is not available.")),
            ClearManager = () => ReportManager(ClearManager?.Invoke() ?? Result.Failure("The manager is not available.")),
            InspectManager = () => ReportManager(InspectManager?.Invoke() ?? Result.Failure("The manager is not available.")),
            // The docked manager's "Make room" box (task 4c4a78ce): whether its panel reserves its strip or covers the windows.
            ManagerMakesRoom = () => manager.State.ManagerDockMakesRoom,
            SetManagerMakesRoom = SetManagerMakesRoom,
            // The docked page's Undock (Deskbar task 1aae707f, TasksBoard.Assistants.cs), read when pressed: the App sets
            // Assistants after this constructor. And which assistant's Run here runs the dock shows.
            CanUndockManager = () => Assistants?.Shown().HasValue ?? false,
            UndockManager = () => ReportManager(UndockAssistant()),
            ManagerRunsPage = () => Assistants?.Shown() is { HasValue: true } project ? project.Value : ManagerSession.PageId,
            // The transcript the task's Inbox page reads Claude's messages and steps from (TasksWindow.Transcript.cs).
            TranscriptOf = transcriptOf is null ? null : ChatSourceOf,
            SubtaskParent = id => tasks.Board.SubtaskParentFor(id)
                .Match(p => new SubtaskParentView(p.Id, p.Title, p.WorkspaceId), () => (SubtaskParentView?)null),
            AddSubtaskHere = (lineId, title, describe, inParentThread) => AddSubtaskInThread(lineId, title, describe, inParentThread).IsSuccess,
            // A subtask in its parent's thread that has a line of its own elsewhere (SubtaskView.HasLine; one without opens
            // in place, task 0eb943d8) and the task window's "Show in the tasks panel": both ask for that very task, so it
            // is let past a filter that hides it (task b0526e18), as "Subtask of" lets a parent through.
            ShowTask = ShowTask,
            SetParent = (id, parent) => Report(tasks.SetParent(id, parent), id).IsSuccess,
            NestTargets = id => tasks.Board.ParentCandidates(id).Select(t => t.Id).ToHashSet(),
            Snooze = (id, choice) => Snooze(id, choice),
            Wake = id => Wake(id),
            // "Pin to top" and "Unpin" in the line's "⋯" menu (task be98c892; PinOnTop).
            PinOnTop = (id, on) => PinOnTop(id, on),
            // The page's "Priority" checkbox and the line menu's "Priority" (Deskbar task 861bbb5a; SetPriority).
            SetPriority = (id, on) => SetPriority(id, on),
            // The page's "Evergreen" checkbox and the line menu's "Evergreen" (Deskbar task 8e5b3ab2; SetEvergreen).
            SetEvergreen = (id, on) => SetEvergreen(id, on),
            // The "Repeat" submenu of both "⋯" menus (task 0b78269e; Repeat).
            Repeat = (id, words) => Repeat(id, words),
            ShowSubtasks = ShowSubtasks,
            // The "Text" tick beside the search box (task b1db5946; SearchInText).
            SearchInText = SearchInText,
            // The "Closed" tick beside it (Deskbar task 43592bc5; SearchInClosed).
            SearchInClosed = SearchInClosed,
            // The Filter sheet's "Waiting for merge" chip (Deskbar task 4d890f8c; FilterWaitingForMerge).
            FilterWaitingForMerge = FilterWaitingForMerge,
            // A paired server's machine chip, and the server filter's own chip × (Deskbar task 5602b339).
            ShowOnServer = ShowOnServer,
            ClearServerFilter = ClearServerFilter,
            FilterMachine = FilterMachine,
            // A person's chip in the Inbox's header, and the person filter's own chip × (Deskbar task 8de0db06).
            FilterPerson = FilterPerson,
            ClearPersonFilter = ClearPersonFilter,
            MachineName = MachineName,
            // The Inbox's "By workspace" checkbox (task 522f234d; GroupByWorkspace).
            GroupByWorkspace = GroupByWorkspace,
            // A workspace caption's click in the Inbox (task 3bec9b6d; FoldWorkspace).
            FoldWorkspace = FoldWorkspace,
            // The page's title: the shown assistant's project (step 2).
            ManagerName = () => ShownName?.Invoke(),
            // A project line's assistant actions (step 2 of the project assistant design; App.OpenAssistant, AskAssistant).
            OpenAssistant = id => Report(OpenAssistant?.Invoke(id) ?? Result.Failure("The assistant is not available.")),
            AskAssistant = id => Report(AskAssistant?.Invoke(id) ?? Result.Failure("The assistant is not available.")),
            MergeLoop = id => Report(MergeLoop?.Invoke(id) ?? Result.Failure("The assistant is not available.")),
            RunOnAssistant = run => Report(RunOnAssistant?.Invoke(run) ?? Result.Failure("The assistant is not available.")),
            // A project line's Close finished and its Undo (Deskbar task d1e06aa0; TasksBoard.Inbox.cs).
            CloseFinished = (project, ids) => CloseFinished(project, ids),
            UndoClosing = project => UndoClosing(project),
            // A project line's Snooze menu (Deskbar task c6dc34b6; TasksBoard.Inbox.cs).
            SnoozeProject = (project, choice) => SnoozeProject(project, choice),
            SetProjectWeekends = (project, on) => SetProjectWeekends(project, on),
            WakeProject = project => WakeProject(project),
            // The Inbox's "Open in windows" checkbox (task 2d8215a1; OpenTasksInWindows).
            OpenTasksInWindows = OpenTasksInWindows,
            // The Inbox's "Claude lines on the bar" checkbox (task a0dabf4c; ShowClaudeLinesOnBar).
            ClaudeLinesOnBar = ShowClaudeLinesOnBar,
            // "Open in window" (task dca4ebeb): the task in a window of its own (OpenWindow).
            OpenWindow = id => OpenWindow(id),
            // "Open in a new workspace" (Deskbar task fdbc8832): the task's page in a new throwaway workspace (OpenInNewWorkspace).
            OpenInNewWorkspace = id => OpenInNewWorkspace(id),
            // "Own workspace" (Deskbar task 683b662c, TasksBoard.OwnWorkspace.cs).
            MakeOwnWorkspace = id => MakeOwnWorkspace(id),
            ShowStats = ShowStats,
            OpenFromStats = OpenFromStats,
            // "Subtask of" in a subtask's thread and "Open parent" in its line's menu (task 54b39c4c).
            OpenParent = OpenParent,
            // A link in a task's text opens in the task's workspace (task 26f15d70, OpenLink).
            OpenLink = OpenLink,
            // A web link's hover button opens it in a workspace of its own (task 05724df6, OpenLinkInNewWorkspace).
            OpenLinkInNewWorkspace = OpenLinkInNewWorkspace,
            // A command's Run button (Deskbar task 5b367f87, RunCommand). Set here in the constructor, before the App's
            // init properties are, so both read RunCommandIn and DescribeRun at the click and the hover.
            RunCommand = RunCommand,
            // Empty for a run over SSH when nothing can say where the session runs: its right-click item then stays hidden.
            DescribeRun = (id, run) => DescribeRun?.Invoke(id, run) ?? (run.OverSsh ? "" : $"Run in {CommandRun.NameOf(run.Shell)}, {(run.InPage ? "with its output on this page" : "in a new terminal")}"),
            // A task id in a task's text is a link to that task (task 1789d0e3). The board is read at each lookup, since
            // tasks.Board is replaced on every change.
            TaskOf = id => TaskMentions.On(tasks.Board)(id),
            ResizeColumns = ResizeColumns,
            // The Cost and Age headers and the Inbox's Sort menu (task b6afd4f1; SortBy).
            SortBy = SortBy,
            // Task links: the picker's candidates, and what a pick, a cross or the menu does.
            LinkCandidates = (id, typed, duplicate) => tasks.Board.LinkCandidates(id, typed, duplicate).Take(LinkChoicesShown)
                .Select(t => LinkView(t, duplicate ? TaskLinkKind.DuplicateOf : TaskLinkKind.Related)).ToArray(),
            MarkDuplicate = (id, of) => Report(tasks.MarkDuplicate(id, of), id).IsSuccess,
            Relate = (id, other) => Report(tasks.Relate(id, other), id).IsSuccess,
            Unrelate = (id, other) => Report(tasks.Unrelate(id, other), id),
            // Fixed by (Deskbar task 29187cc1): "Fixed by…" picks the fixer, and the fixed-by line's cross removes it.
            MarkFixedBy = (id, by) => Report(tasks.MarkFixedBy(id, by), id).IsSuccess,
            UnmarkFixedBy = id => Report(tasks.UnmarkFixedBy(id), id),
            // "Mark deployed" on a Done line (task 8470d176, phase 2): Petre saw it running, so the ring fills.
            MarkDeployed = id => Report(tasks.MarkDeployed(id, TaskService.MarkedByHand), id),
            // "Reevaluate" (task 3dd07539): the task's session looks at the task again; a refusal shows on the task's line.
            // Inside the usage reserve it asks first (task 7b445bda); No does nothing and says so on the line.
            Reevaluate = id => Report(this.goPastReserve(id, OwnWork.Reevaluate) ? tasks.Reevaluate(id) : Result.Failure(NotPastReserve), id),
            // The Stop button (task e58a63c4): ClaudeTaskActions.StopTurn; a refusal (nothing working any more, only a
            // terminal session) shows on the task's line, how the stop went lands in its thread.
            StopClaude = stopClaude is null ? null : id => Report(tasks.Board.Tasks.TryFirst(t => t.Id == id)
                .ToResult($"No task with id {id}").Bind(stopClaude), id),
            // "Stop Claude's turn and send now" under the comment box (task 060f6502): the comment, posted the way the
            // box posts it (Comment), with the stop asked for. Only where Stop is: it stops the same sessions. The box shows
            // the tick on every open Claude task, idle or working (task b237f02f, TasksWindow.TicksStopAndSend).
            CommentStoppingTurn = stopClaude is null ? null : (id, markdown) => Comment(id, markdown, stopsTurn: true).IsSuccess,
            // STOP AND SEND FOR WAITING COMMENTS (Deskbar task 7db38826, TaskService.StopAndSendWaiting): beside a comment
            // marked "sent, not read yet", and the box's Stop and send pressed with nothing typed. Only where Stop is, as
            // above. A refusal (none waits any more, the task closed) shows on the task's line.
            StopAndSend = stopClaude is null ? null : comment => Report(tasks.StopAndSend(comment), TaskOfComment(comment)),
            StopAndSendWaiting = stopClaude is null ? null : id => Report(tasks.StopAndSendWaiting(id), id).IsSuccess,
            // "Close when finished" beside Stop (Deskbar task 4283d685): the mark, with whether a turn runs now by the same
            // count the Stop button shows by (workingOf), so a press after the turn already ended closes at once instead of
            // waiting for a turn end that will not come. A refusal shows on the task's line.
            // A message Deskbar is taking to the session counts as a turn under way too (Deskbar task 8a32d629, Busy): the
            // button shows on an idle task now, and a press right after a comment, while its resume is still in flight,
            // must wait for the turn that comment starts rather than close before Claude ever sees it.
            CloseWhenFinished = (id, on) => Report(tasks.Board.Tasks.TryFirst(t => t.Id == id).ToResult($"No task with id {id}")
                .Bind(task => tasks.SetCloseWhenFinished(id, on, Busy(task))), id).IsSuccess,
            // The mode line under a page's comment box (task 423db406): what it shows of the session the page follows, and
            // the menu's switch; a refusal shows on the task's line, a switch that fails says why in its thread.
            SessionModeOf = sessionModeOf is null ? null : (id, session, fromTranscript) =>
                tasks.Board.Tasks.TryFirst(t => t.Id == id).Map(task => sessionModeOf(task, session, fromTranscript)).GetValueOrDefault(),
            SwitchMode = switchMode is null ? null : (id, session, mode) => Report(tasks.Board.Tasks.TryFirst(t => t.Id == id)
                .ToResult($"No task with id {id}").Bind(task => switchMode(task, session, mode)), id),
            // The model's pill (task 86347515), the same way.
            SessionModelOf = sessionModelOf is null ? null : (id, session, fromTranscript) =>
                tasks.Board.Tasks.TryFirst(t => t.Id == id).Map(task => sessionModelOf(task, session, fromTranscript)).GetValueOrDefault(),
            SwitchModel = switchModel is null ? null : (id, session, model) => Report(tasks.Board.Tasks.TryFirst(t => t.Id == id)
                .ToResult($"No task with id {id}").Bind(task => switchModel(task, session, model)), id),
            // Start anyway and Hold (task baf83d68): a refusal shows on the task's line, how it went lands in its thread.
            StartAnyway = startAnyway is null ? null : id => Report(tasks.Board.Tasks.TryFirst(t => t.Id == id)
                .ToResult($"No task with id {id}").Bind(startAnyway), id),
            Hold = hold is null ? null : id => Report(tasks.Board.Tasks.TryFirst(t => t.Id == id)
                .ToResult($"No task with id {id}").Bind(hold), id),
            HoldUntilLimits = holdUntilLimits is null ? null : id => Report(tasks.Board.Tasks.TryFirst(t => t.Id == id)
                .ToResult($"No task with id {id}").Bind(holdUntilLimits), id),
            ShowInbox = ShowInbox,
            // Closed lines leave once he leaves the list: the pointer out of the panel, another Inbox tab (task 0469ea9b,
            // TasksBoard.LineHold.cs).
            PointerLeft = PointerLeft,
            LeftList = LeftList,
            OpenPage = OpenPage,
            Select = Select,
            PermissionsOf = PermissionsOf, AnswerPermission = AnswerPermission, AnswerSuggestion = AnswerSuggestion,
            AnswerDialog = AnswerDialog, AnswerPlan = AnswerPlan,
            AnswerWithOption = AnswerWithOption,
            McpServersOf = id => this.mcpServers(id),
            PickMcp = (id, ticked) => Report(this.mcpPick(id, ticked), id),
            AnswerMoveOffer = AnswerMoveOffer,
        };

        // Taken before the subscriptions below exist, so the first StateChanged pulse is compared with this state
        // (RefreshIfShownStateChanged), as the StartWith(...).Skip(1) it replaces did.
        shownState = ShownStateKey();
        subscriptions = new CompositeDisposable(
            // Coalesced (TasksBoard.Coalesce.cs): a burst of commits draws once. Inline while one of Petre's own moves runs,
            // since the held list keeps that draw's arrangement (Moving, TasksBoard.LineHold.cs).
            tasks.Changed.Subscribe(_ =>
            {
                if (moving) Refresh();
                else RefreshSoon();
            }),
            // A goal added, renamed, done or deleted (from the pipe, later the planner) changes the goal filter's label
            // and choices and, with G1, whether goals show at all.
            goals?.Changed.Subscribe(_ => RefreshSoon()) ?? Disposable.Empty,
            // A new list of Claude's sessions may change what an open thread says of them (working, idle, ended).
            // Coalesced with the reconcile commit that usually follows it (TasksBoard.Coalesce.cs).
            sessionsChanged?.Subscribe(_ => RefreshSoon()) ?? Disposable.Empty,
            // Only a change the window shows (whole-PR review, minor 4): the workspaces (names, colours, groups, order),
            // which workspace is in front (where a new note goes) and the List / Matrix switch. Every other state pulse,
            // a window moving or a stats tick, used to rebuild the whole view for nothing; tasks have their own pulse.
            //
            // ON THE UI THREAD, ALWAYS (task 07d4b83d, "current workspace takes a long time to refresh the tasks when i
            // change workspace"). A desktop switch pulses StateChanged from the thread Windows raises its desktop change
            // on, an MTA one, and this used to redraw right there: WPF threw ("The calling thread must be STA"), the
            // manager's OnDesktopEvent caught and traced it (29 times in one day's trace), and the comparison had already
            // taken the new workspace as seen, so the next pulse on the UI thread matched and drew nothing. The panel
            // stayed on the old workspace's tasks until an unrelated change (a task edited, a session list arriving)
            // happened to redraw it. So the pulse is moved onto the window's dispatcher BEFORE the comparison, which
            // then only ever runs on one thread (OnUiThread, RefreshIfShownStateChanged).
            manager.StateChanged.Subscribe(_ => OnUiThread(RefreshIfShownStateChanged)),
            this.selection.Changed.Subscribe(_ => window.PaintSelection(this.selection.Current)),
            // The grip goes on the edge facing the windows, which follows the edge the panel docks on (TasksPanel.Edge
            // says the current one at once, then each change).
            panel.Edge.Subscribe(window.SetInnerEdge),
            // The width the panel docked at (Task 8 fix round 1): a dock at a new width, on another screen, at another
            // scale or from the grip, may cross 850 or 780, so the view is made again (View reads it). The window's
            // signature holds only the two flags, so a new width that crosses neither draws nothing.
            panel.DockedWidth.Subscribe(width =>
            {
                dockedWidth = width;
                Refresh();
            }),
            // Petre's touches on the panel, which hold the lines still while a thread is open (task 106bc422,
            // TasksBoard.LineHold.cs).
            WatchTouches(),
            // MIDNIGHT FOR THE INBOX'S RECENT TAB (Deskbar task 21476d41, review finding). Its captions (Today,
            // Yesterday, Earlier) and its seven-day cut are worked out from the clock when the view is made, and the
            // window's own minute tick only rewrites the times on the lines. Without this, on a quiet machine nothing
            // rebuilt the view after midnight, and yesterday's tasks stayed under "Today". A minute's check of the
            // local date is enough: the redraw is skipped by the window when nothing drawn changed.
            // The same tick writes the coalescing's trace line (TasksBoard.Coalesce.cs, TraceCoalesced).
            Observable.Interval(TimeSpan.FromMinutes(1)).Subscribe(_ => OnUiThread(() =>
            {
                RefreshOnNewDay();
                TraceCoalesced();
            })),
            // PARKING'S TICK (task 878ffef8, TasksBoard.Parking.cs): a task window untouched for ten minutes whose task
            // does not need Petre goes to its group's Parked workspace. A minute is fine enough for a ten-minute wait.
            Observable.Interval(TimeSpan.FromMinutes(1)).Subscribe(_ => OnUiThread(() => ParkWindows(mayPark: true))));
        shownDay = DateOnly.FromDateTime(this.now().LocalDateTime);
    }

    // The local date the Inbox was last made for (RefreshOnNewDay); read and written on the UI thread only.
    DateOnly shownDay;

    // A new local day: the view is made again, while the Inbox shows, so the Recent tab's captions follow the calendar.
    void RefreshOnNewDay()
    {
        var day = DateOnly.FromDateTime(now().LocalDateTime);
        if (day == shownDay) return;
        shownDay = day;
        if (InboxShown) Refresh();
    }

    // How many tasks the link picker lists under its box (task links): enough to find one by a word or two, few enough
    // to stay inside the thread.
    const int LinkChoicesShown = 8;

    // The width the panel last docked at, DIPs; None before its first dock (View falls back to the saved width then).
    Maybe<double> dockedWidth = Maybe<double>.None;

    // The ShownStateKey the window was last drawn for (or the board was built with). Read and written on the UI thread
    // only, by RefreshIfShownStateChanged; set before the StateChanged subscription exists, so the first pulse compares
    // against the state the board started from.
    string shownState = "";

    // Set by Dispose: a pulse queued onto the dispatcher before the subscriptions went away finds the board gone and
    // draws nothing.
    bool disposed;

    // The StateChanged half of the redraw: draws when, and only when, something the window shows changed.
    void RefreshIfShownStateChanged()
    {
        if (disposed) return;
        var key = ShownStateKey();
        if (key == shownState) return;
        shownState = key;
        // A state pulse is a background one (a desktop switch, a pipe command): coalesced (TasksBoard.Coalesce.cs).
        RefreshSoon();
    }

    // Runs the action on the window's thread: at once when already there (every pulse but a desktop switch, and every
    // test, so a redraw stays synchronous for them), otherwise queued with InvokeAsync, which does not hold Windows'
    // desktop-change thread while the panel draws (Invoke would, and could deadlock against a UI thread waiting on COM).
    void OnUiThread(Action action)
    {
        if (window.Dispatcher.CheckAccess()) action();
        else window.Dispatcher.InvokeAsync(action);
    }

    // What of the workspace state the window shows, as text: compared, never parsed.
    string ShownStateKey() =>
        string.Join('|', manager.State.Workspaces.Select(w => $"{w}"))
        + "|" + string.Join('|', manager.State.Groups.Select(g => $"{g}"))
        + $"|{manager.CurrentWorkspaceId}|{manager.State.TasksMatrix}|{manager.State.TasksInbox}"
        // The projects' snoozes (Deskbar task c6dc34b6): the pipe's `project snooze` and the sweep change only these when
        // the project has no open task, yet the quiet line and the weekend tick must follow.
        + "|" + string.Join(',', (manager.State.ProjectSnoozes ?? new Dictionary<Guid, Deskbar.Core.Tasks.ProjectSnooze>()).Select(kv => $"{kv.Key}{kv.Value}"))
        // The manager's question (task 61e4d143): `task ask`, `task answered` and the user's reply change only
        // AppState.Manager, so without this the open panel would drop their pulse and show the line late.
        + $"|{ShownRecord?.Question}|{ShownRecord?.AskedAt}"
        // The manager's answer (task 2c5de076) the same way: the turn's end, opening the manager and its window coming
        // to the front change only Answer and AnsweredAt.
        + $"|{ShownRecord?.Answer}|{ShownRecord?.AnsweredAt}"
        // The user's messages on the manager's page (task 6c4c067f): a send changes only Messages, and the page must draw it.
        + $"|{ShownRecord?.Messages?.Count}|{ShownRecord?.Messages?.LastOrDefault()?.Id}"
        // Every project assistant's question, answer and dot (step 2): each shows on its project's line in the Inbox.
        + "|" + string.Join(',', (manager.State.Assistants ?? new Dictionary<Guid, ManagerRecord>())
            .Select(kv => $"{kv.Key}{kv.Value.Question}{kv.Value.Answer}{kv.Value.Unread}{kv.Value.Replying}"
                // ...and its page's messages and session: an undocked assistant's page shows them whatever the dock shows
                // (Deskbar task 1aae707f).
                + $"{kv.Value.SessionId}{kv.Value.Messages?.Count}{kv.Value.Messages?.LastOrDefault()?.Id}"))
        // The projects and which are open (InboxProjects): `deskbar.cmd project` and Settings change only these, and the
        // Inbox's project lines must follow (review finding).
        + "|" + string.Join('|', manager.State.Projects.Select(p => $"{p.Id}{p.Name}{string.Join(';', p.Workspaces)}"))
        + "|" + string.Join(',', manager.State.InboxOpenProjects)
        // The assistants' do-next lists (step 2, `task project-next`) change only AppState.ProjectNext, and the project's
        // line must draw the new one at once (review finding).
        + "|" + string.Join(',', (manager.State.ProjectNext ?? new Dictionary<Guid, ProjectNext>()).Select(kv => $"{kv.Key}{kv.Value.At:O}{kv.Value.Text}"));

    /// <summary>
    /// The window's handle, created if it is not yet: what the App pins to every desktop, opts out of the window list
    /// and brings forward, and what the tests ask tiling about.
    /// </summary>
    public nint EnsureHandle() => new WindowInteropHelper(window).EnsureHandle();

    /// <summary>Whether the panel is open: the user's word, as TasksPanel keeps it (open from Show to Hide).</summary>
    public bool IsOpen => panel.IsShown;

    /// <summary>
    /// The task whose page the Inbox shows right now (task fcdf47f1: "current is the task open in the inbox"), for the
    /// manager's prompt hook (ManagerSession.OpenTaskLine). None while the panel is closed (a closed panel keeps its last
    /// page id until the next open folds it) or while it draws a list rather than a page.
    /// </summary>
    public Maybe<Guid> OpenInboxPage =>
        PanelPageShown && window.InboxPageShown is { } id ? id
            // With the Inbox's "Open in windows" ticked (task 2d8215a1) tasks are read in their own windows, not as pages,
            // so the current task is the one whose window was used last, while it is still open. The manager's own
            // window is the one in front as the user writes to it, so "in front" cannot be the test.
            : OpensTasksInWindows && lastTaskWindow is { } last && taskWindows.ContainsKey(last) ? last
            : Maybe<Guid>.None;

    // Whether the panel is open and draws a task's page rather than its list.
    bool PanelPageShown => IsOpen && window.InboxPageContent is not null && window.InboxPageShown is not null;

    // The task whose window was activated last (task 2d8215a1), for OpenInboxPage. Cleared when that window closes.
    Guid? lastTaskWindow;

    // The panel's saved state (AppState.TasksPanel), or the default for a file that never had one: closed, 460 DIP.
    TasksPanelState PanelState => manager.State.TasksPanel ?? TasksPanelState.Default;

    /// <summary>The bar's "All tasks" (or "+N more") line: a hidden panel shows, a shown one hides.</summary>
    public void Toggle()
    {
        if (IsOpen) Hide();
        else Show();
    }

    /// <summary>
    /// `tasks-window show`, and a line's single click on the bar (through ShowTask). A panel already open comes forward
    /// with its view as it was. A hidden one opens at the default view (open tasks, every workspace, goal and assignee,
    /// no thread open; the "Current workspace" checkbox stays ticked when it was) and docks at the width saved for it, and the saved state says it is open.
    /// </summary>
    //
    // THE WINDOW NEVER ACTIVATES ITSELF (fix round 1, Critical 1, kept for the panel). It is shown without activation and
    // then handed to Arrived, whose seam (the App's, through Arrive) raises it and then activates it.
    public void Show()
    {
        if (IsOpen)
        {
            Arrived();
            return;
        }
        OpenFresh();
        Arrived();
    }

    /// <summary>
    /// A kind button on the bar (task a0dabf4c, FloatingBar.KindButtons.cs): the panel shown, or brought forward as Show
    /// does, then, while the Inbox is its view, turned to the kind's tab and scrolled to its section
    /// (TasksWindow.ShowInboxSection). With List or Matrix chosen it only shows: those views have no tabs to turn to.
    /// Never hides the panel, as the Waiting on you group line never did: a press means "show me these".
    /// </summary>
    // THE BUTTON'S NUMBER IS WHAT THE PANEL SHOWS (review of task a0dabf4c). The bar counts the tasks on every workspace,
    // whatever the panel's filters say, so the press lifts every filter that hides lines (open tasks, every workspace, no
    // Claude switch, goal or assignee, no search), for this look only: nothing is saved, and the next fresh open starts
    // from the saved filters again (OpenFresh). Without this, "Current workspace" or the Claude switch (which takes the
    // Done tasks out of Needs you, task e11a8854) made "58 finished" open on a section of 3, or on none. Stats drawn over
    // the Inbox is put away too, as the manager's button does (ShowManagerInInbox): it hides the Inbox's list.
    public void ShowKind(BarKind kind)
    {
        Show();
        if (!PanelState.Inbox) return;
        statsShown = false;
        filter = TaskFilter.Open;
        where = TaskWorkspaceFilter.All;
        claudeFilter = ClaudeSessionFilter.Off;
        waitingForMerge = false;
        hostFilter = Maybe<Machine>.None;
        personFilter = Maybe<string>.None;
        goalFilter = TaskGoalFilter.All;
        assigneeFilter = TaskAssigneeFilter.All;
        // The box empties with the search, as RevealPastSearch does: the controller's search first, so the TextChanged
        // the box raises finds nothing to change.
        var searching = search != TaskSearch.None;
        search = TaskSearch.None;
        if (searching) window.ClearSearch();
        Refresh();
        window.ShowInboxSection(BarKinds.TabOf(kind), BarKinds.SectionsOf(kind));
    }

    /// <summary>
    /// The start-up reopen of a panel left open (AppState.TasksPanel.Open, kept so by Shutdown): drawn and docked like a
    /// Show, but never brought forward or activated, so a start at sign-in takes the keyboard from nothing. Until the
    /// bar's first notice the panel only remembers it is wanted, and docks on that notice (TasksPanel.Show).
    /// </summary>
    public void Restore()
    {
        if (IsOpen) return;
        OpenFresh();
        ReopenInboxPage();
    }

    // THE INBOX PAGE LEFT OPEN COMES BACK (Deskbar task 7328dd4f, Petre: "when deskbar restarts, bring back the open convo
    // in the inbox strip"). Shutdown saves the page on show (AppState.TasksPanel.OpenPage); here, right after the fresh
    // open, it opens again the way ShowTask opens a page, but without Show's Arrived, so a start still does not bring the
    // panel forward or take the keyboard. Only while the Inbox is the view and "Open in windows" is off, since otherwise no
    // page was drawn, and only for a task that still exists and is not closed (deleted or closed since: the list, as a
    // fresh open; a closed task cannot stay selected, View's selection.KeepOnly drops it). The saved filters are left as
    // they are: the window marks the page first (TasksWindow.ReopenPage), so the board keeps its task in the view past
    // them, as it does for any open page. The saved page is spent once read, so a start after a crash, which skips
    // Shutdown, does not bring back an old one.
    void ReopenInboxPage()
    {
        var saved = PanelState.OpenPage;
        if (saved is not null) _ = manager.SaveTasksPanel(PanelState with { OpenPage = null });
        if (!PanelState.Inbox || OpensTasksInWindows || saved is not { } id) return;
        if (!tasks.Board.Tasks.Any(t => t.Id == id && t.IsOpen)) return;
        selection.Select(id);
        LetPastFilters(id);
        expanded.Add(id);
        window.ReopenPage(id);
        window.PaintSelection(selection.Current);
        Refresh();
        // With a thread open on the picked task, the Inbox reads this as an explicit show and opens its page
        // (TasksWindow.InboxFollowsSelection with open set).
        window.ScrollToSelected();
    }

    // The task whose page the panel's Inbox draws right now, null for its list or the manager's page; what Shutdown saves.
    Guid? OpenInboxPageNow => PanelPageShown && !window.ManagerPageShown ? window.InboxPageShown : null;

    /// <summary>
    /// `tasks-window hide`, the toolbar's ×, Alt+F4 and the bar's toggle: the panel gives its strip back and hides, the
    /// view ends, and the saved state says it is closed.
    /// </summary>
    public void Hide()
    {
        // Never once the app is going: the state Shutdown saved is the one the next start reads.
        if (shutDown) return;
        // Lines he closed that stayed while he was at the panel (task af38579b, UndoWindowOver) are done with: the panel
        // he went through them in is going, so the next open does not show them struck through.
        LetOverClosesGo();
        panel.Hide();
        window.Dismiss();
        // A task window or an Inbox page open on one of those tasks drew it struck through with Undo: redrawn, so it does
        // not offer an Undo that would now answer "Nothing to undo" (review).
        RefreshTaskWindows();
        Remember(open: false);
    }

    // A hidden panel opens: every filter back to its default, every thread folded, the view drawn, then the panel docked
    // at its saved width (it waits for the bar's first notice if there has been none) and the selected task scrolled into
    // view (ruling 21: the window scrolls to it when it opens).
    void OpenFresh()
    {
        filter = TaskFilter.Open;
        // The "Current workspace" checkbox (AppState.TasksPanel.CurrentWorkspace, task ed1a01fc) and the "Claude working"
        // chip (task 93fa0b9b), now the three-way Claude switch (AppState.TasksPanel.ClaudeSwitch, task 10b49554), are the
        // filters a fresh open keeps.
        // The Inbox's group button (AppState.TasksPanel.CurrentGroup, task 6f96cb6e) is kept the same way.
        where = PanelState.CurrentGroup ? TaskWorkspaceFilter.CurrentGroup
            : PanelState.CurrentWorkspace ? TaskWorkspaceFilter.Current
            : TaskWorkspaceFilter.All;
        claudeFilter = PanelState.ClaudeSwitch;
        waitingForMerge = PanelState.WaitingForMergeOnly;
        hostFilter = Maybe<Machine>.None;
        personFilter = Maybe<string>.None;
        goalFilter = TaskGoalFilter.All;
        assigneeFilter = TaskAssigneeFilter.All;
        // The window empties its search box in its own Open (TasksWindow.Open), so the box and this agree.
        search = TaskSearch.None;
        statsShown = false;
        expanded.Clear();
        window.ShowProblem(null);
        lineProblem = null;
        window.PaintSelection(selection.Current);
        window.Present(Drawn(View()));
        window.Open();
        panel.Show(PanelState.Width);
        Remember(open: true);
        window.ScrollToSelected();
    }

    // The grip's drag end (TasksWindowActions.ResizePanel): the width saved, then the panel re-docked at it in place. The
    // width goes in unclamped; TasksPanel clamps it against the screen it docks on.
    // The new width may cross one of the lines' thresholds (slim below 850, the Matrix from 780; Task 8), so every line
    // redraws once, here at the drag's end and never during it. The re-dock's DockedWidth pulse does that (see the
    // constructor); the Refresh after it draws nothing then (the signature is the same), and covers a panel not docked
    // yet, whose view still reads the saved width. A drag that crosses neither threshold draws nothing.
    void ResizePanel(double widthDips)
    {
        _ = manager.SaveTasksPanel(PanelState with { Width = widthDips });
        panel.SetWidth(widthDips);
        Refresh();
    }

    // Whether the panel is open, saved with the width as it is (a no-op when nothing changed, WorkspaceManager).
    void Remember(bool open) => _ = manager.SaveTasksPanel(PanelState with { Open = open });

    // The window, shown without activation, comes to Petre: through the App's seam (raise, then activate), or, with no
    // seam, activated where it is. The keyboard goes to the toolbar only then (see TasksWindow.FocusBoard). Nothing to
    // bring forward while the window is not on screen yet, before the bar's first notice: activating a hidden window
    // would only take the foreground from Petre's own.
    // The seam answers whether it activated the window: it does not when the panel is not on the desktop in front (a
    // failed pin, see Arrive), and then the keyboard is left alone too, since focusing the window would activate it.
    //
    // NOT OVER A FULL-SCREEN WINDOW (manual step 64n, measured 2026-11-25). While the panel stands behind a video or
    // another full-screen window on its screen (TasksPanel.BehindFullScreen), raising it would put it over that window
    // and activating it would take the keyboard from it: the trace read "shown behind the full-screen window" and then,
    // 40 ms later, "raised and activated". So it stays where the panel put it, unfocused, and comes on top by itself on
    // the first tick after the full-screen window has gone (TasksPanel.ReclaimTopmost).
    //
    // A refusal right after the window was shown is tried again for a moment (ComeForward, TasksBoard.Arrival.cs): the
    // shell places a newly shown window on a desktop a little later, and until then the seam cannot tell it is in front.
    void Arrived() => ComeForward(window, panel);

    /// <summary>
    /// The App's bring-forward, in its order: <paramref name="raise"/> the window to the top of the z-order, then
    /// <paramref name="activate"/> it, then trace the arrival. Only when the panel is on the desktop in front
    /// (<paramref name="onCurrentDesktop"/>); otherwise it is traced and left alone. Answers whether it activated it.
    /// </summary>
    //
    // RAISED BEFORE IT IS ACTIVATED (2026-11-23, Petre: "tasks should become a top window, now it's behind somewhere").
    // Activation alone does not promise the top of the z-order: SetForegroundWindow on a window that already is the
    // foreground window changes nothing (measured on the hidden desktop), and the window could already be the foreground
    // one (TasksWindow.FocusBoard says how). So `raise` puts it on top first, a z-order change Windows allows a process
    // for its own window without any foreground right, and only then is it activated.
    //
    // NO MOVE ANY MORE. The floating window lived on one desktop and was moved to the desktop in front before it was
    // activated, since activating a window on another desktop takes Windows there (fix round 1, Critical 1). The panel
    // is pinned to every desktop (the App, after its first show), so it is normally on the desktop in front.
    //
    // BUT A PIN CAN FAIL (it is only traced, and retried on the next show; Task 6 review, Minor 1). A panel whose pin
    // failed stays on the desktop it was first shown on, and IsVisible still says true from another desktop, so a Show
    // from there would activate it and Windows would follow it back: the old trap. So it is activated only when it is
    // on the desktop in front, which a pinned window always is (App.OnDesktopInFront).
    internal static bool Arrive(nint hwnd, Func<bool> onCurrentDesktop, Action raise, Action activate, Action<string> trace)
    {
        if (!onCurrentDesktop())
        {
            trace($"tasks panel 0x{hwnd:X}: not on the desktop in front (its pin failed?), left there rather than taking you to it");
            return false;
        }
        raise();
        activate();
        // One line per arrival, so a live check reads whether the window really ended up in front.
        trace($"tasks panel 0x{hwnd:X}: raised and activated, foreground now 0x{Windows.Monitoring.NativeMethods.GetForegroundWindow():X}");
        return true;
    }

    /// <summary>
    /// The tiling surface's "ours": Deskbar keeps its own windows out of the grid (the bar, Manage, its dialogs), and the
    /// tasks panel with them, since a docked panel is not a tile (spec "The panel window"). The floating window was the
    /// one exception ("maybe even tile it", 2026-11-23) until it became the panel. A task window (TaskDetailWindow), and an
    /// undocked assistant's (Deskbar task 1aae707f; OrdinaryWindow lists both), is
    /// the exception now: an ordinary window with a title bar, on the taskbar and in Alt+Tab, it tiles like any other
    /// app's window instead of floating over the grid (task 4c746a42: "should not hover on top, but be docked as regular
    /// windows are").
    /// </summary>
    internal static bool KeptFromTiling(nint hwnd) => FloatingBar.IsOwnWindow(hwnd) && !OrdinaryWindow.Is(hwnd);

    /// <summary>
    /// Puts the window at the top of the z-order of its band (the topmost one, for the panel), without activating it and
    /// without moving or sizing it (HWND_TOP, SWP_NOACTIVATE).
    /// </summary>
    internal static void RaiseToTop(nint hwnd) =>
        Windows.Monitoring.NativeMethods.SetWindowPos(hwnd, 0, 0, 0, 0, 0,
            Windows.Monitoring.NativeMethods.SWP_NOMOVE | Windows.Monitoring.NativeMethods.SWP_NOSIZE | Windows.Monitoring.NativeMethods.SWP_NOACTIVATE);

    /// <summary>Redraws an open window from the board as it is now; the window skips it when nothing it shows changed.</summary>
    internal void Refresh()
    {
        // This draws the board as it is now, so a coalesced redraw still queued has nothing left to draw
        // (TasksBoard.Coalesce.cs).
        redrawPending = false;
        // Drawn records the arrangement handed over, which a held list keeps next (task 106bc422, TasksBoard.LineHold.cs).
        if (window.IsOpen) window.Present(lastView = Drawn(View()));
        RefreshManagerDock();
        RefreshAssistantWindows();
        RefreshTaskWindows();
        // A task that asks again calls its parked window back (TasksBoard.Parking.cs, task 878ffef8); parking itself
        // waits for the minute's tick.
        ParkWindows(mayPark: false);
    }

    // --- task windows (task dca4ebeb) ---------------------------------------------------------------------------------
    //
    // WHAT THEY ARE. A task in a window of its own: an ordinary, resizable window with a title bar, on the taskbar and in
    // Alt+Tab, showing the whole description, the question or status line in full, every comment (none cut short), the
    // sessions and the subtasks, and editing the title and description in a large box. The panel is 360 DIP and more,
    // which is too narrow to read or write a long brief in; this is where a long task is read (mockup approved
    // 2026-11-25, docs/superpowers/specs/2026-11-25-task-window-design.md).
    //
    // WHERE THEY OPEN. On the task's own workspace (Deskbar task 6fd73502, Petre: "when opening tasks in their own
    // windows, open them in their own workspaces"; it replaced his first pick, the desktop in front). A click, `task
    // open` and the menu's "Open in window" move the window to the workspace's desktop and switch there with it
    // (BringTaskWindowForward); an add box's start moves it there without switching, so Petre stays where he was typing
    // (ShowTaskWindowHere). A task on no workspace, or on one whose desktop cannot be found, opens on the desktop in front
    // as before, and a window already open elsewhere is moved to where it belongs before it is brought forward, since
    // activating it where it is would take Windows to that desktop. One place, shared by every task window, is remembered across restarts
    // (AppState.TaskWindow, "remember size and position"); a second window opened while one is up is cascaded a little
    // so it does not sit exactly over the first. The windows open when the app closes come back at the next start, each
    // where it was (Deskbar task de17bc89, see REOPENED AT START below).
    //
    // HOW THEY STAY CURRENT. Every redraw of the board (a task changed, a session list arrived, a workspace renamed)
    // redraws each open task window from the board as it is, whether or not the panel is open, and the window skips a
    // redraw that would draw the same thing. A task that is deleted closes its window. A refusal on a task shows on
    // its line in the panel and in its own window only; one on no task on the panel's problem line and every window's

    /// <summary>
    /// "Open in window" on a line's menu (the panel's and the bar's), the thread's button and `task open <id>`: the task
    /// in a window of its own, or its window brought forward when it already has one. Fails for an unknown task.
    /// </summary>
    /// <param name="id">The task.</param>
    /// <param name="activate">
    /// False: the window opens, or comes to the desktop in front, on top of the other windows, but the keyboard stays
    /// where Petre was typing (task 7b17a573: "don't even take me away from my current thread"). An add box's start
    /// passed it from task 2d3ccb8d until task bb7c200c, when that start stopped opening any window; the windows reopened
    /// at start use the same no-activation path (RestoreWindows). Every click on "Open in window" activates, as before.
    /// </param>
    // His touch (Deskbar task acca670c): an open by hand is stamped (TaskService.Opened), which puts the task on top of the
    // Recent tab. Only this entry stamps: the private one below also reopens the windows of the last run at start, which
    // he did not open now.
    public Result OpenWindow(Guid id, bool activate = true) =>
        OpenWindow(id, activate, restore: null).Tap(() => tasks.Opened(id));

    // OpenWindow, or with `restore` a window reopened at start where it was left (RestoreWindows, Deskbar task de17bc89):
    // its own place instead of the shared one, never cascaded, minimized again when it was, on the workspace it was on
    // (the task's own when that workspace is gone or was never known), and put there without a switch, an activation
    // or a raise (PutTaskWindowBack).
    //
    // With `into` (OpenInNewWorkspace, Deskbar task fdbc8832) the window goes to that workspace instead of the task's own.
    Result OpenWindow(Guid id, bool activate, OpenTaskWindow? restore, Maybe<Guid> into = default)
    {
        if (shutDown) return Result.Failure("Deskbar is closing");
        var task = tasks.Board.Tasks.TryFirst(t => t.Id == id);
        if (task.HasNoValue) return Report(Result.Failure($"No task with id {id}"));
        // Where the window belongs: the task's workspace (task 6fd73502, see WHERE THEY OPEN above), read from the board
        // now, so a task moved to another workspace since its window opened brings the window along on the next open. A
        // reopened window goes back to the workspace it was left on, while that workspace still exists.
        // A task with an own workspace that still exists (Deskbar task 683b662c, TasksBoard.OwnWorkspace.cs) opens its
        // window there, over both the task's workspace and the one a reopened window was left on.
        var home = into.HasValue ? into
            : OwnWorkspaceOf(task.Value) is { HasValue: true } own ? own
            : restore is { Workspace: { } left } && manager.State.Workspaces.Any(w => w.Id == left)
                ? Maybe<Guid>.From(left)
                : task.Value.WorkspaceId;
        if (!taskWindows.TryGetValue(id, out var shown))
        {
            shown = NewTaskWindow();
            // The board's actions, but a close pressed in this window closes the window too (WindowActions).
            shown.Actions = WindowActions(id);
            // Each move, resize or close saves the one shared place (a no-op when unchanged); a close also lets go of it.
            // Not while the window is on a tiled workspace (task 4c746a42): the grid chose that rectangle, not Petre, and
            // saving it would make the next task window on an untiled workspace open at a tile's size. Every one also
            // updates the list of open windows a start reopens (Deskbar task de17bc89), tiled or not: a tiled window is
            // reopened on its workspace, where the grid places it again.
            var window = shown;
            shown.PlaceChanged = place =>
            {
                // Nor while it waits on a Parked workspace (task 878ffef8): a window parked from a tiled workspace keeps
                // its tile's rectangle there, and that is the grid's choice too.
                if (!OnTiledWorkspace(window.EnsureHandle()) && !OnParkedWorkspace(window.EnsureHandle())) _ = manager.SaveTaskWindow(place);
                RememberOpenWindows();
            };
            shown.Leaving = () =>
            {
                taskWindows.Remove(id);
                // A closed window is not parked anywhere (task 878ffef8).
                parkedFrom.Remove(id);
                if (lastTaskWindow == id) lastTaskWindow = null;
                // A close from this window waiting on a menu has no window left to close (see CLOSE IN A TASK WINDOW).
                if (windowCloseWaitsOnMenu == id) windowCloseWaitsOnMenu = null;
                // A window Petre closed (or whose task was deleted) is not reopened; RememberOpenWindows does nothing once
                // the app is shutting down, so the windows closing with it stay listed (see Shutdown).
                RememberOpenWindows();
                // Its glow on the bar goes with it (task 65ddc874).
                ForgetWindowGlow(id);
            };
            // The window used last is the manager's "current task" while tasks open in windows (OpenInboxPage). Looking at
            // it also answers its glow on the bar (task 65ddc874, SeeWindow).
            shown.Activated += (_, _) =>
            {
                lastTaskWindow = id;
                SeeWindow(id);
            };
            shown.Present(DetailOf(task.Value));
            // The new window opens on the desktop in front, click or quiet open alike, and is moved to the task's workspace
            // once the shell has placed it (BringTaskWindowForward or ShowTaskWindowHere below); a click then switches
            // there with it. No switch before the first show: see NO SWITCH BEFORE A NEW WINDOW'S FIRST SHOW above.
            // Listed BEFORE it opens (review of task 6fd73502): showing a window can pump messages on this thread, and a
            // second open of the same task arriving in that pump (a double click, `task open`) must find this window
            // rather than make another. The cascade counts the windows open before this one.
            var cascade = restore is null ? taskWindows.Count : 0;
            taskWindows[id] = shown;
            shown.Open(restore?.Place ?? manager.State.TaskWindow, cascade: cascade, activate: activate,
                minimized: restore?.Minimized ?? false);
            RememberOpenWindows();
            // Its handle exists now, so a window opened on a task that already waits on Petre glows from the start
            // (task 65ddc874), unless it opened in front of him and so was seen as it came.
            SyncWindowGlow();
            // And once more when the App has put it on its workspace (see RememberAfterPlacing).
            _ = undoTimer(RememberAfterPlacing, RememberOpenWindows);
        }
        if (restore is not null)
        {
            // Back on its workspace and nothing more (see PutTaskWindowBack); the tests have none and leave it here.
            PutTaskWindowBack?.Invoke(shown.EnsureHandle(), home);
            return Result.Success();
        }
        // Opened or brought forward: the manager's "current task" while tasks open in windows (OpenInboxPage, task
        // 2d8215a1), set here as well as on activation, since Windows may not activate it at once.
        lastTaskWindow = id;
        if (!activate)
        {
            // Shown on top without the keyboard (see the activate parameter), on the task's workspace without switching
            // there; a window already open on another desktop is moved first, as the activating path does.
            if (ShowTaskWindowHere is { } show) show(shown.EnsureHandle(), home);
            else shown.ShowHere();
            return Result.Success();
        }
        if (BringTaskWindowForward is { } bring) bring(shown.EnsureHandle(), home);
        else shown.ActivateHere();
        return Result.Success();
    }

    // OPEN IN A NEW WORKSPACE (Deskbar task fdbc8832; Petre: "add a button that will open that task in a new, throwaway
    // workspace that doesn't disrupt my current workspace; as a sibling workspace, in the group with the current. if
    // current isn't grouped, group it"). The button is on every line's "⋯" menu (panel and bar), on a List line's strip
    // and an Inbox line's hover strip right after Open in window, and in the task page's header, where it takes that page.
    //
    // The App makes the workspace (WorkspaceManager.NewThrowawayBesideCurrent: right below the one in front, in its group,
    // a group made for it when it had none, its settings copied, marked as a throwaway), then the task's page opens, or the
    // one already open is taken, and goes there through the path every task window takes to its workspace
    // (BringTaskWindowForward: placed by the shell, moved, and Petre switched into it). Nothing else moves, so the
    // workspace he was on keeps its windows. Closing the page empties the new workspace, and it goes (task 8299224a);
    // renaming it keeps it.

    /// <summary>
    /// "Open in a new workspace": the task's page, opened or taken from where it is, in a new throwaway workspace right
    /// below the one in front, and Petre with it (see the header above). Fails for an unknown task or when the workspace
    /// cannot be made; the refusal shows on the task's line.
    /// </summary>
    public Result OpenInNewWorkspace(Guid id)
    {
        if (shutDown) return Result.Failure("Deskbar is closing");
        var task = tasks.Board.Tasks.TryFirst(t => t.Id == id);
        if (task.HasNoValue) return Report(Result.Failure($"No task with id {id}"));
        ClickTrace.Write($"task in new workspace: task {id.ToString()[..8]}, {(taskWindows.ContainsKey(id) ? "its window open" : "no window yet")}");
        return Report(
            (NewThrowawayWorkspace is { } make
                ? make(task.Value.Title)
                : Result.Failure<Guid>("Opening a task in a new workspace is not available here."))
            .Bind(workspace => OpenWindow(id, activate: true, restore: null, into: Maybe.From(workspace)))
            // His touch (Deskbar task acca670c), as the public OpenWindow stamps it.
            .Tap(() => tasks.Opened(id)), id);
    }

    // REOPENED AT START (Deskbar task de17bc89, Petre: "open tasks should return to their places after deskbar is
    // restarted"). The windows open when the app was last left are listed in AppState.OpenTaskWindows, each with its own
    // place, whether it was minimized, and the workspace it was on. The list is kept as windows open, move and close,
    // and written whole by Shutdown just before they close with the app, which is the only moment a window moved to
    // another desktop with Win+Tab or a drag on the bar is noticed (nothing tells the board of that move). A crash keeps
    // the list as it was at the last open, move or close. A start reopens each one quietly: at its place, on its
    // workspace, without a switch or the keyboard (OpenWindow with `restore`). Two things cannot come back as
    // they were. A maximized window reopens at its normal size, since Windows cannot maximize a window without
    // activating it (TaskDetailWindow.OnSourceInitialized), and that would take the keyboard, or take Petre to its
    // desktop. And one on an unnamed desktop goes to its task's workspace, since only workspaces are saved.

    /// <summary>
    /// Reopens the task windows open when the app was last left (AppState.OpenTaskWindows), each where it was, without
    /// taking the keyboard. A window whose task has been deleted since is dropped from the list. Called once at start.
    /// Returns how many windows it reopened, so the App knows whether the held Tiler has anything to wait for (Tiler's
    /// HELD AT START, Deskbar task 848f34a0).
    /// </summary>
    public int RestoreWindows()
    {
        var reopened = manager.State.OpenTaskWindows.Where(w => tasks.Board.Tasks.Any(t => t.Id == w.Task)).ToList();
        // A window left parked goes back where it came from when its task asks (TasksBoard.Parking.cs, task 878ffef8).
        reopened.Where(w => w.ParkedFrom is not null).ToList().ForEach(w => parkedFrom[w.Task] = w.ParkedFrom!.Value);
        // Not listed again one by one while they open: a window just shown sits on the desktop in front until it is put
        // back (PutTaskWindowBack, a little later), and listing it then would save that desktop's workspace as its own.
        restoring = true;
        try
        {
            reopened.ForEach(w => OpenWindow(w.Task, activate: false, restore: w));
        }
        finally
        {
            restoring = false;
        }
        // The list as it was, less the windows whose task is gone. Not when the board holds no task at all: that is a
        // tasks.json that could not be read (the App only traces it), and saving would forget every window for good.
        if (tasks.Board.Tasks.Count > 0) _ = manager.SaveOpenTaskWindows(reopened);
        return reopened.Count;
    }

    // Set while RestoreWindows reopens the windows (see there).
    bool restoring;

    // The open task windows saved as the list a start reopens (see REOPENED AT START), unless the app is shutting down
    // (the windows then close with it and must stay listed) or reopening them (RestoreWindows). Each window's place is read from the window; its workspace
    // from the desktop it is on, else the one saved for it before, since a window just opened or reopened is on no
    // desktop for a moment. A window with no place yet keeps its saved entry too.
    //
    // RE-ENTRANCY (review of task de17bc89). WorkspaceOfWindow asks the virtual-desktop service, a COM call that pumps
    // messages on this thread, so an open, a close or Shutdown can run in the middle of a pass. The windows are
    // therefore copied out before the first question, a window that closed meanwhile is left out at the end, a pass
    // that finds the app shutting down or reopening by then saves nothing (Shutdown's own snapshot stands), and a pass
    // asked for while one runs makes the running one go round again rather than racing it.
    void RememberOpenWindows()
    {
        if (shutDown || restoring) return;
        if (remembering)
        {
            rememberAgain = true;
            return;
        }
        remembering = true;
        try
        {
            do
            {
                rememberAgain = false;
                var before = manager.State.OpenTaskWindows;
                var open = taskWindows.ToList().Select(pair =>
                {
                    var was = before.FirstOrDefault(w => w.Task == pair.Key);
                    var workspace = (WorkspaceOfWindow?.Invoke(pair.Value.EnsureHandle()) ?? Maybe<Guid>.None)
                        .Map(id => (Guid?)id).GetValueOrDefault(was?.Workspace);
                    // Where a parked window goes back to (task 878ffef8), so a restart keeps it.
                    var parkedFromHere = parkedFrom.TryGetValue(pair.Key, out var left) ? left : (Guid?)null;
                    return pair.Value.Place() is { } now
                        ? new OpenTaskWindow(pair.Key, now.Place, workspace, now.Minimized) { ParkedFrom = parkedFromHere }
                        : was is null ? null : was with { Workspace = workspace, ParkedFrom = parkedFromHere };
                }).OfType<OpenTaskWindow>().ToList();
                if (shutDown || restoring) return;
                _ = manager.SaveOpenTaskWindows(open.Where(w => taskWindows.ContainsKey(w.Task)).ToList());
            }
            while (rememberAgain && !shutDown && !restoring);
        }
        finally
        {
            remembering = false;
        }
    }

    // A pass of RememberOpenWindows is running, and another was asked for meanwhile (see RE-ENTRANCY above).
    bool remembering;
    bool rememberAgain;

    // How long after an open the list is taken again: the App puts a new window on its workspace once the shell has
    // placed it, retrying ArriveTries times ArriveRetry apart, so by then each window sits where it belongs and its
    // workspace reads right. Without it a crash before the next move or close would keep the desktop it first showed on.
    // A property, not a static field: ArriveRetry lives in another part of this class, and the order static fields of
    // separate partial files are set in is not defined.
    static TimeSpan RememberAfterPlacing => TimeSpan.FromTicks(ArriveRetry.Ticks * (ArriveTries + 2));

    // CLOSE IN A TASK WINDOW CLOSES THE WINDOW (Deskbar task 35cad1d8, Petre: "when i press close task in a window, close
    // that window too"). A task window's "Close task" (the page's row and header button, the "⋯" menu's Close, and the old
    // look's menu item) calls the board's Close like the panel's does, and until then the window stayed up showing the
    // closed task with Undo. Now, once the task is really closed, the window goes as if Petre had closed it himself, so
    // it is not reopened at the next start (Leaving). Undo stays on the task's line in the panel and on the bar, for its
    // six seconds; an Undo there brings the task back but not the window.
    //
    // ONLY A CLOSE PRESSED IN THAT WINDOW, FOR THAT WINDOW'S TASK. Each window gets the board's actions with the three
    // close actions wrapped (WindowActions). A close from the panel or the bar leaves an open window alone (it shows the
    // closed task and Undo, as before), and so does a close of another task from this window's page (a subtask's line
    // in the parent's window closes the subtask, not the parent's window).
    //
    // A CLOSE THAT OPENS A MENU INSTEAD. On a task Claude still works on, or one that is not finished, Close opens the
    // panel's stop menu or "Close anyway" menu (TasksBoard.Close) and closes nothing. Those menus' items call the board's
    // own StopClaudeAndClose and CloseAnyway, not the window's, so the window's close remembers its task here
    // (windowCloseWaitsOnMenu) and the menu's item, when it closes that task, closes the window (AfterWindowMenu). A menu
    // dismissed with Esc leaves the mark behind until that window goes (Leaving drops it) or any window's close starts
    // it afresh; meanwhile a close of the same task from the panel closes the window, which shows a closed task by then.
    Guid? windowCloseWaitsOnMenu;

    // The board's actions for the window of task `windowTask`: the same, but each close is followed by CloseFromWindow.
    TasksWindowActions WindowActions(Guid windowTask) => actions with
    {
        Close = id => CloseFromWindow(windowTask, id, () => Close(id)),
        StopClaudeAndClose = id => CloseFromWindow(windowTask, id, () => Close(id, stopClaude: true)),
        CloseAnyway = id => CloseFromWindow(windowTask, id, () => Close(id, anyway: true)),
        // A link clicked in this window opens in the workspace the window is on (Deskbar task ffb4737e, see OpenLink).
        // The handle is looked up at the click, so a window broken out or moved since it opened is read where it is now.
        OpenLink = (id, uri) => OpenLink(id, uri, taskWindows.GetValueOrDefault(windowTask) is { } shown
            ? Maybe.From(new WindowHandle(shown.EnsureHandle()))
            : Maybe<WindowHandle>.None),
    };

    // One close from a task window: the close itself, then the window, when it was the window's own task and it is now
    // closed. A close that succeeded with the task still open opened a menu in its place (see A CLOSE THAT OPENS A MENU).
    Result CloseFromWindow(Guid windowTask, Guid id, Func<Result> close)
    {
        windowCloseWaitsOnMenu = null;
        var result = close();
        if (id != windowTask) return result;
        if (IsClosed(id)) CloseTaskWindow(id);
        else if (result.IsSuccess) windowCloseWaitsOnMenu = id;
        return result;
    }

    // A menu's close (the stop menu's or "Close anyway"), which a task window's close may have opened.
    Result AfterWindowMenu(Guid id, Result result)
    {
        if (windowCloseWaitsOnMenu != id) return result;
        windowCloseWaitsOnMenu = null;
        if (IsClosed(id)) CloseTaskWindow(id);
        return result;
    }

    bool IsClosed(Guid id) => tasks.Board.Tasks.Any(t => t.Id == id && t.Status == TaskStatus.Closed);

    // The window goes once the click that closed the task has finished: a button clicks on the release, and that release
    // is still being routed through the window's page (whose renderer draws on it, TaskDetailWindow.EnterInboxLook), so
    // closing the window under it would leave the rest of the route to a window already gone. Input priority, as the panel's menus run their items.
    void CloseTaskWindow(Guid id)
    {
        if (taskWindows.GetValueOrDefault(id) is not { } shown) return;
        shown.Dispatcher.BeginInvoke(() =>
        {
            // Still this task's window and still closed: an Undo in the moment between leaves it up.
            if (taskWindows.GetValueOrDefault(id) == shown && IsClosed(id)) shown.Close();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>Whether the task has a window open (for the tests and the bar's menu).</summary>
    internal bool HasWindow(Guid id) => taskWindows.ContainsKey(id);

    /// <summary>For the tests: the task's open window, if any.</summary>
    internal TaskDetailWindow? WindowOf(Guid id) => taskWindows.GetValueOrDefault(id);

    // Each open task window drawn again from the board; one whose task is gone (deleted) closes. Then which of them glow on
    // the bar, from the same board (task 65ddc874, TasksBoard.WindowGlow.cs).
    void RefreshTaskWindows()
    {
        using var pass = drawPass();
        taskWindows.ToList().ForEach(pair => tasks.Board.Tasks.TryFirst(t => t.Id == pair.Key).Match(
            task => pair.Value.Present(DetailOf(task)),
            () => pair.Value.CloseForGood()));
        SyncWindowGlow();
    }

    // What a task window draws: the task's line with its thread open (comments, sessions, subtasks), the workspaces for
    // its "Move to…" menu, and the clock its times are told against.
    TaskDetailView DetailOf(TaskItem task) =>
        WithInboxPage(new(RowOf(task, open: true), WorkspaceChipMenu.Entries(manager.State, withNone: true, tasks: tasks.Board.Tasks), now()), task);

    public void Filter(TaskFilter shown)
    {
        filter = shown;
        Refresh();
    }

    /// <summary>
    /// The toolbar's workspace filter: all, one workspace or none from its menu, or Current from the "Current workspace"
    /// checkbox, which follows the workspace in front and is remembered across opens (AppState.TasksPanel.CurrentWorkspace;
    /// see OpenFresh).
    /// </summary>
    public void FilterWorkspace(TaskWorkspaceFilter shown)
    {
        where = shown;
        // A no-op write when the choice keeps it as it was (SaveTasksPanel compares).
        _ = manager.SaveTasksPanel(PanelState with { CurrentWorkspace = shown.FollowsCurrent, CurrentGroup = shown.FollowsCurrentGroup });
        Refresh();
    }

    // THE WORKSPACE FILTER AS IT APPLIES NOW (task 6f96cb6e): "This workspace" becomes the workspace in front, and the
    // group button the workspaces of that workspace's group (TaskWorkspaceFilter.Resolved has the rules). Every draw and
    // every check resolves through here, so the two follow a desktop switch alike.
    TaskWorkspaceFilter Resolve(TaskWorkspaceFilter choice)
    {
        // TaskWorkspaceId: standing in a throwaway, "this workspace" is the one it came from (task 81f2c1ae).
        var current = manager.TaskWorkspaceId;
        var group = CurrentGroup().Map(g => g.Id);
        var members = group.Match(id => manager.State.Workspaces.Where(w => w.GroupId == id).Select(w => w.Id).ToArray(), () => []);
        return choice.Resolved(current, group, members);
    }

    // The group of the workspace in front: none on an unnamed desktop or a workspace that stands alone. Its name labels the
    // Inbox's group button.
    Maybe<Core.Domain.Group> CurrentGroup() =>
        manager.TaskWorkspaceId
            .Bind(id => manager.State.Workspaces.TryFirst(w => w.Id == id))
            .Bind(w => w.GroupId is { } groupId ? manager.State.Groups.TryFirst(g => g.Id == groupId) : Maybe<Core.Domain.Group>.None);

    /// <summary>The toolbar's goal filter: every goal, no goal, or one goal (see the header).</summary>
    public void FilterGoal(TaskGoalFilter shown)
    {
        goalFilter = shown;
        Refresh();
    }

    /// <summary>The toolbar's "Assigned" filter (Ruling 57): me, Claude or all.</summary>
    public void FilterAssignee(TaskAssigneeFilter shown)
    {
        assigneeFilter = shown;
        Refresh();
    }

    /// <summary>
    /// The search box's text, on every keystroke (see the header). Text that is the same as before (the window emptying
    /// an already empty box on a fresh open) redraws nothing.
    /// </summary>
    //
    // NO DEBOUNCE, ON PURPOSE. A board holds tens of tasks, so narrowing, grouping and counting them is far under a
    // keystroke's time, and the window draws nothing when what it would draw is unchanged (TasksWindow.Draw). Narrowing
    // at once is what makes the box feel live; a delay would only add lag. Revisit if a board ever holds thousands.
    public void Search(string text)
    {
        if (search.Text == text) return;
        // The words go to the title only unless the "Text" tick is on (task b1db5946, TaskSearch "Titles only by default").
        search = new TaskSearch(text, PanelState.SearchInText);
        // WORDS TYPED ON A PAGE THAT DO NOT FIND ITS TASK LEAVE THE PAGE for the matches (review of task d5c3b3a9). The open
        // page's task is kept in the view past every filter (TaskViews.WithOpenPage), which is right for a change he did
        // not make, but Ctrl+F on a page and typing is him asking for another list: folding the thread drops the keep, and
        // the page, with no row left, goes back to the list of matches (TasksWindow.DrawInboxPage), as it always did.
        LeaveOpenPageIf(t => !search.Admits(t) && search.Found(tasks.Board) != t.Id);
        // A search by id that finds a task (task 6e4dc116) leaves the Stats view: the box stays on screen there, and Stats
        // counts the whole board, so the task asked for would otherwise never appear. A word search leaves it alone.
        if (statsShown && search.Found(tasks.Board).HasValue) statsShown = false;
        Refresh();
    }

    /// <summary>
    /// The three-way Claude switch (task 10b49554, see the header): off, every task with a live session, only working or
    /// only idle, remembered across opens and restarts (AppState.TasksPanel.ClaudeFilter). The window passes Off when the
    /// part already on is clicked again.
    /// </summary>
    public void FilterClaude(ClaudeSessionFilter shown)
    {
        KeepClaudeFilter(shown);
        Refresh();
    }

    /// <summary>
    /// The Filter sheet's "Waiting for merge" chip (Deskbar task 4d890f8c): on, only the tasks whose mark is
    /// InboxMark.WaitsForMerge. Remembered across opens and restarts (AppState.TasksPanel.WaitingForMergeOnly).
    /// </summary>
    public void FilterWaitingForMerge(bool on)
    {
        KeepWaitingForMerge(on);
        Refresh();
    }

    /// <summary>
    /// A click on a paired server's machine chip (Deskbar task 5602b339): the panel opens, if it is not open, listing only
    /// the tasks running on that server; the same server again shows every task. The one entry point for it, so the bar's
    /// per-server load button (task 12bb31f2) filters exactly as a chip does. By the server's id, never its name.
    /// </summary>
    public void ShowOnServer(Guid server)
    {
        var machine = Machine.Of(server);
        var again = hostFilter.Map(m => m == machine).GetValueOrDefault(false) && IsOpen;
        // Show first: a hidden panel's OpenFresh clears every filter, this one included.
        Show();
        hostFilter = again ? Maybe<Machine>.None : Maybe.From(machine);
        // THE CLICK MEANS "SHOW ME WHAT RUNS THERE" (review of task 5602b339): every other filter that could hide those tasks
        // is lifted for this look, as a bar kind button does (ShowKind), nothing saved, so the next fresh open starts from
        // the saved filters again. Without it a saved "Working" switch or "Current workspace" emptied the list under the
        // chip of an idle task on another workspace. Stats steps aside too, or the click would change nothing visible.
        if (!again)
        {
            statsShown = false;
            filter = TaskFilter.Open;
            where = TaskWorkspaceFilter.All;
            claudeFilter = ClaudeSessionFilter.Off;
            waitingForMerge = false;
            personFilter = Maybe<string>.None;
            goalFilter = TaskGoalFilter.All;
            assigneeFilter = TaskAssigneeFilter.All;
            var searching = search != TaskSearch.None;
            search = TaskSearch.None;
            if (searching) window.ClearSearch();
        }
        LeavePageOutsideHostFilter();
        Refresh();
    }

    /// <summary>
    /// The server the panel lists only the tasks of, while it is open; none otherwise. The bar's server load button draws a
    /// blue rim on that server (server-first placement PR 2, FloatingBar.ServerLoad.cs).
    /// </summary>
    // The filter now names a machine (this PC or a server); only a server filter draws a rim on a server button.
    public Maybe<Guid> ServerFilter => IsOpen ? hostFilter.Bind(machine => machine.Server) : Maybe<Guid>.None;

    /// <summary>The server filter's chip × (InboxFilter.Host): every task again.</summary>
    public void ClearServerFilter()
    {
        hostFilter = Maybe<Machine>.None;
        Refresh();
    }

    /// <summary>A paired server's machine name for a chip or a sentence, "the server" while it is not known.</summary>
    internal string MachineName(Guid server) => machineOf(server).GetValueOrDefault("the server");

    /// <summary>A machine's name for a chip or a sentence: "this PC", or the server's (<see cref="MachineName(Guid)"/>).</summary>
    internal string MachineName(Machine machine) => machine.Server.Match(MachineName, () => "this PC");

    /// <summary>
    /// A machine chip in the Inbox's workspace row (Deskbar task 5602b339, option B of
    /// https://claude.ai/artifact/1XjhT92txtWb32pmSBy4y9): only the tasks running on that machine, or every task again when
    /// it is the one already chosen. Unlike a line's chip (ShowOnServer) it lifts no other filter: the row's own counts are
    /// taken under them, so the chip's number is what the click shows.
    /// </summary>
    public void FilterMachine(Machine machine)
    {
        hostFilter = hostFilter.Map(m => m == machine).GetValueOrDefault(false) ? Maybe<Machine>.None : Maybe.From(machine);
        LeavePageOutsideHostFilter();
        Refresh();
    }

    // A MACHINE FILTER LEAVES AN OPEN PAGE WHOSE TASK DOES NOT RUN THERE (Deskbar-reports #86, Deskbar task be7c23d5). The
    // open page's task is kept in the view past every filter (TaskViews.WithOpenPage), so with a page open on a task
    // running on this PC, "Only tasks running on IT-PC094" still listed it, in the Pinned section when it was pinned, and
    // it read as running on the server: the half of the report that d077ef48's fix of the kept selection (hostAdmitted in
    // Present) did not reach. A machine chip is him asking for another list, as words typed on a page are, so the page is
    // left the way Search leaves it: its thread folds, and the page, with no row left, goes back to the list. A page on a
    // task that does run there stays, and so does one whose session there ends later while he reads it (the filter is
    // only checked here, when it is turned on).
    void LeavePageOutsideHostFilter()
    {
        if (hostFilter.HasValue) LeaveOpenPageIf(t => !HostFilter.Admits(hostFilter, t));
    }

    /// <summary>
    /// A person's chip in the Inbox's header (Deskbar task 8de0db06, Core's PersonFilter): only the tasks they are on, or
    /// every task again when it is the person already picked. The other filters stay, as under a machine chip, since the
    /// chip's number is taken under them. An open page of a task without the person is left, for the reason
    /// LeavePageOutsideHostFilter gives.
    /// </summary>
    public void FilterPerson(string login)
    {
        personFilter = personFilter.Map(p => string.Equals(p, login, StringComparison.OrdinalIgnoreCase)).GetValueOrDefault(false)
            ? Maybe<string>.None
            : Maybe.From(login);
        LeaveOpenPageIf(t => !PersonFilter.Admits(personFilter, t));
        Refresh();
    }

    /// <summary>The person filter's chip × (InboxFilter.Person): every task again.</summary>
    public void ClearPersonFilter()
    {
        personFilter = Maybe<string>.None;
        Refresh();
    }

    // Leaves the Inbox page open now for the list when `leaves` says its task is not in the list he asked for: its thread
    // folds, which drops TaskViews.WithOpenPage's keep, and the page, with no expanded row left, goes back to the list
    // (TasksWindow.DrawInboxPage). Shared by the search (words that do not find the page's task) and the machine filter
    // (a task that does not run there), so both leave a page the same way.
    void LeaveOpenPageIf(Func<TaskItem, bool> leaves)
    {
        if (InboxShown && window.InboxPageToKeep is { } paged && expanded.Contains(paged)
            && tasks.Board.Tasks.TryFirst(t => t.Id == paged).Map(leaves).GetValueOrDefault(false))
            expanded.Remove(paged);
    }

    /// <summary>
    /// The "Text" tick beside the search box (Deskbar task b1db5946, Petre: "have a tick near search to include text,
    /// search in titles only by default"): ticked, the typed words are also looked for in the status line, the question,
    /// the description and the comments; unticked, in the title alone (TaskSearch.InText). Saved at once and kept across
    /// opens and restarts (AppState.TasksPanel.SearchInText). The search in force takes the tick at once, so the list
    /// narrows or widens under the words already typed without another keystroke.
    /// </summary>
    public void SearchInText(bool on)
    {
        _ = manager.SaveTasksPanel(PanelState with { SearchInText = on });
        search = search with { InText = on };
        // Unticking is asking for another list, as typing words that miss it is (Search): a page whose task only the
        // texts matched goes back to the list of matches instead of staying past the search.
        LeaveOpenPageIf(t => !search.Admits(t) && search.Found(tasks.Board) != t.Id);
        Refresh();
    }

    /// <summary>
    /// The "Closed" tick beside "Text" (Deskbar task 43592bc5, Petre: "when searching, add a checkbox next to text for
    /// searching inside closed as well"): ticked, the typed words find closed tasks too, listed after the matches of the
    /// status filter in force. Saved at once and kept across opens and restarts (AppState.TasksPanel.SearchInClosed). With
    /// the box empty it changes nothing: the Open and closed chip is the way to list closed tasks without a search.
    /// </summary>
    public void SearchInClosed(bool on)
    {
        var was = SearchesClosed;
        _ = manager.SaveTasksPanel(PanelState with { SearchInClosed = on });
        // Unticked on a closed task's page that only the tick let through: back to the matches, as unticking "Text" does.
        if (was && !on)
            LeaveOpenPageIf(t => t.Status == TaskStatus.Closed && !TaskViews.Lists(filter, t) && !search.MatchesId(t) && !search.MatchesPullRequest(t));
        Refresh();
    }

    // Whether the "Closed" tick adds closed tasks to the list now: only to a search, and only under a status filter that
    // does not list them already.
    bool SearchesClosed => PanelState.SearchInClosed && !search.IsBlank && filter is not (TaskFilter.Closed or TaskFilter.OpenAndClosed);

    /// <summary>
    /// The toolbar's "Subtasks" checkbox (task 173ef268): ticked, subtasks are drawn under their parent; unticked, they
    /// fold into the parent's line, which counts them (TaskViews.FoldSubtasks has the rule). Saved at once and kept
    /// across opens and restarts (AppState.TasksPanel.HideSubtasks), so the redraw reads it back from the state.
    /// </summary>
    public void ShowSubtasks(bool on)
    {
        // A no-op write when it is already so (SaveTasksPanel compares); the redraw below then still runs, harmlessly.
        _ = manager.SaveTasksPanel(PanelState with { HideSubtasks = !on });
        Refresh();
    }

    /// <summary>
    /// The Inbox's "By workspace" checkbox in the Filter sheet (task 522f234d): ticked, each section's lines are grouped
    /// by workspace under "Everywhere" (InboxWorkspaceGroups, task 5fbb78ea); unticked, they keep the List's order with no
    /// workspace captions. Saved at once and kept across opens and restarts (AppState.TasksPanel.UngroupWorkspaces), as
    /// "Subtasks" is, so the redraw reads it back from the state.
    /// </summary>
    public void GroupByWorkspace(bool on)
    {
        // A no-op write when it is already so (SaveTasksPanel compares); the redraw below then still runs, harmlessly.
        _ = manager.SaveTasksPanel(PanelState with { UngroupWorkspaces = !on });
        Refresh();
    }

    /// <summary>
    /// A click on a workspace's caption in the Inbox (task 3bec9b6d): folds the workspace, so its lines are hidden in every
    /// section and every tab, or shows them again. <paramref name="key"/> is InboxWorkspaceGroups.FoldKey of the run (its
    /// workspace's id, Guid.Empty for the run with no workspace). Saved at once and kept across opens and restarts
    /// (AppState.InboxFoldedWorkspaces), as the Filter sheet's boxes are, so the redraw reads it back from the state.
    /// </summary>
    public void FoldWorkspace(Guid key, bool fold)
    {
        // A project's line (InboxProjects) folds the other way round: projects start folded, so the OPEN ones are kept.
        if (manager.State.Projects.Any(p => p.Id == key))
        {
            var open = manager.State.InboxOpenProjects;
            // A project is a bar group (Deskbar task 715d31b6): a fold of the group's caption saved before that would keep
            // it folded under the group button, where projects do not apply, so opening the project clears it too.
            if (!fold && manager.State.InboxFoldedWorkspaces.Contains(key))
                _ = manager.SaveInboxFoldedWorkspaces(manager.State.InboxFoldedWorkspaces.Where(k => k != key).ToArray());
            if (open.Contains(key) != fold) return;
            _ = manager.SaveInboxOpenProjects(fold ? open.Where(k => k != key).ToArray() : [.. open, key]);
            Refresh();
            return;
        }
        var folded = manager.State.InboxFoldedWorkspaces;
        if (folded.Contains(key) == fold) return;
        _ = manager.SaveInboxFoldedWorkspaces(fold ? [.. folded, key] : folded.Where(k => k != key).ToArray());
        Refresh();
    }

    /// <summary>
    /// The Inbox's "Open in windows" checkbox in the Filter sheet (task 2d8215a1): ticked, a task opened while the Inbox is
    /// the view opens in a window of its own (OpenTask, and TasksWindow.OpenInboxPage for a line's click); unticked, as a
    /// page inside the panel. Saved at once and kept across opens and restarts (AppState.TasksPanel.TasksInWindows). A
    /// page already open in the panel when it is ticked stays until it is left: the box changes how the next task opens.
    /// </summary>
    public void OpenTasksInWindows(bool on)
    {
        // A no-op write when it is already so (SaveTasksPanel compares); the redraw below then still runs, harmlessly.
        _ = manager.SaveTasksPanel(PanelState with { TasksInWindows = on });
        Refresh();
    }

    /// <summary>
    /// The Inbox's "Keep Claude lines when full" checkbox in the Filter sheet (task a0dabf4c, 700c05fa): ticked, the bar draws the Claude
    /// tasks assigned to the user as lines among the notes even when it is full; unticked (the default), they are lines while
    /// they fit and fold into one small button per kind once the bar is full (FloatingBar.KindButtons.cs). Saved at once and kept
    /// across opens and restarts (AppState.TasksPanel.ClaudeLinesOnBar); the save pulses the state, which rebuilds the bar.
    /// </summary>
    public void ShowClaudeLinesOnBar(bool on)
    {
        _ = manager.SaveTasksPanel(PanelState with { ClaudeLinesOnBar = on });
        Refresh();
    }

    /// <summary>
    /// An add box's task the usage reserve's No kept unstarted (task b120db86, ClaudeTaskSeams.ShowHeldTask): the panel comes
    /// forward on it (ShowTask, which in the Inbox is the task's page), so it does not read as dropped. Until task bb7c200c
    /// every add-box start came here and, by default, opened the task's own window (task 2d3ccb8d; Manage's "Open a
    /// started task in its own window", task bf20f870, chose between the two). A start that goes now opens nothing: the
    /// bar's "running · pending" chip lists it.
    /// </summary>
    public Result ShowAddedTask(Guid id)
    {
        if (shutDown) return Result.Failure("Deskbar is closing");
        // OpenWindow says an unknown task as a failure; ShowTask would select it and open the panel on nothing.
        if (!tasks.Board.Tasks.Any(t => t.Id == id)) return Result.Failure("that task is no longer on the board");
        ShowTask(id);
        return Result.Success();
    }

    // Whether a task opened now goes to a window of its own (task 2d8215a1): the box is ticked and the Inbox is the
    // panel's chosen view. Chosen, not shown: Stats drawn over the Inbox still counts, since a Stats line is one of the
    // ways a task is opened. With List or Matrix chosen the box is not drawn, so it does not act either.
    bool OpensTasksInWindows => PanelState.Inbox && PanelState.TasksInWindows;

    /// <summary>
    /// A task opened from outside the panel's list (task 2d8215a1): the bar's single click on a task line, the "Claude
    /// started" notice, a Stats line and "Open parent". With the Inbox's "Open in windows" ticked, the task opens in a
    /// window of its own (OpenWindow) and is picked in the panel, which is otherwise left as it is, not opened or brought
    /// forward. Otherwise the panel comes forward on it, as it always did (ShowTask). "Show in the tasks panel" on a task
    /// window keeps calling ShowTask itself, since that one asks for the panel by name.
    /// </summary>
    public void OpenTask(Guid id)
    {
        if (!OpensTasksInWindows)
        {
            ShowTask(id);
            return;
        }
        // Picked, so its line is the lit one when the panel is looked at; the selection's Changed pulse repaints it. An
        // open panel brings the line into view, its tab included, as a terminal in front does (Reveal); a closed one
        // stays closed.
        selection.Select(id);
        Reveal();
        // OpenWindow says an unknown task on the problem line itself.
        _ = OpenWindow(id);
    }

    // The switch's state and its saved copy move together, so whatever turns it off (the switch, a task it hides being
    // shown) is what the next open starts with. A no-op write when nothing changes (SaveTasksPanel compares). The old
    // chip's flag is cleared on the way, so it cannot turn the switch back on at the next open (AppState.ClaudeSwitch).
    void KeepClaudeFilter(ClaudeSessionFilter shown)
    {
        claudeFilter = shown;
        _ = manager.SaveTasksPanel(PanelState with { ClaudeFilter = shown, ClaudeWorking = false });
    }

    // The chip's state and its saved copy move together, as the switch's do, so whatever turns it off (the chip, its × under
    // the folded sheet, a task it hides being shown) is what the next open starts with.
    void KeepWaitingForMerge(bool on)
    {
        waitingForMerge = on;
        _ = manager.SaveTasksPanel(PanelState with { WaitingForMergeOnly = on });
    }

    // Whether a session of the task is working right now (task 10b49554): the count the session halos wear, from the App's
    // ClaudeActivity. What splits the Claude working block and what the switch's working and idle parts show.
    // A task Deskbar is taking a message to counts too (task 573d3323, ClaudeTaskActions.TakingMessage): its session may not
    // be live yet while a cold conversation is compacted, so only the marks that ask no live session (a Done task's, a
    // replied question's) change by it; the working block's split is among tasks with a live session already.
    bool Busy(TaskItem task) => workingOf(task) > 0 || takingMessage(task);

    // THE HEADER'S DIVIDER DRAG END (task 3df2d28f): the full line's column widths saved with the panel, then a redraw so
    // the view carries them. The window already shows them (it resized every line live during the drag); the redraw
    // draws nothing new unless something else changed meanwhile. A no-op write when the drag ended where it began.
    public void ResizeColumns(TaskColumnWidths widths)
    {
        _ = manager.SaveTasksPanel(PanelState with { Columns = widths });
        Refresh();
    }

    /// <summary>
    /// The sort the List's headers and the Inbox's Sort menu pick (task b6afd4f1, TaskSorts has the rules): saved at once
    /// and kept across opens and restarts (AppState.TasksPanel.Sort), one setting for both views, so the redraw reads it
    /// back from the state.
    /// </summary>
    public void SortBy(TaskSort sort)
    {
        _ = manager.SaveTasksPanel(PanelState with { Sort = sort });
        Refresh();
    }

    public void ToggleThread(Guid id)
    {
        if (!expanded.Remove(id)) expanded.Add(id);
        Refresh();
    }

    // --- actions ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// A single click on a line (Ruling 54, Petre: "clicking a task should open that task; double clicking takes me to the
    /// workspace and window"): the task is picked, in both views, and its comment thread opens. It goes nowhere; a
    /// double-click does (<see cref="Go"/>). RULING 63 (Petre: "it should also be collapsible"): a click TOGGLES, so a click on
    /// a line whose thread is open collapses it again (the task stays picked). Esc collapses the selected one too
    /// (TasksWindow.Escape).
    /// </summary>
    public void Pick(Guid id)
    {
        selection.Select(id);
        if (!expanded.Remove(id)) expanded.Add(id);
        Refresh();
    }

    /// <summary>
    /// Up, Down, Home and End in the panel (TasksWindow.Keys.cs, task b61f79de): the task becomes the selected one and its
    /// line scrolls into view as little as it takes, and NOTHING ELSE. Unlike <see cref="Pick"/> it leaves every thread as
    /// it is, so walking down a list does not unfold each line on the way; Enter does what the click does. The selection's
    /// Changed pulse repaints the highlight (the subscription in the constructor), so no redraw is needed.
    /// </summary>
    public void Select(Guid id)
    {
        selection.Select(id);
        window.RevealSelected();
    }

    /// <summary>
    /// The selected task's line scrolled into view while the panel is open (TasksWindow.RevealSelected); closed, nothing
    /// happens and the panel is not opened. For a selection made from outside the panel (task 4846fde1: a Claude task's
    /// terminal brought to the front).
    /// </summary>
    public void Reveal()
    {
        if (!IsOpen) return;
        // The App calls this right after a change whose redraw may still be queued (TasksBoard.Coalesce.cs).
        FlushPendingRedraw();
        window.RevealSelected();
    }

    /// <summary>
    /// The bar's single click on a task line (Ruling 54), a Stats line, a subtask's "Open parent" and a task link: the
    /// panel comes forward (opening when it was hidden) on that task, picked, scrolled into view and expanded to its
    /// thread. It goes nowhere.
    /// </summary>
    public void ShowTask(Guid id)
    {
        // EVERY FILTER THAT WOULD HIDE THE TASK LETS IT THROUGH (task acd76fbe, Petre: "clicking a task will open it in
        // the tasks list"). The bar shows tasks of every workspace, so with the panel open on "this workspace", a status,
        // an assignee or a goal, a click on a line could pick a task the panel does not draw, and the click looked like it
        // did nothing. It used to let only a closed task through (task links); now it is LetPastFilters, as a Stats line
        // and "Open parent" already were, and the search and the Claude working chip after it (RevealPastSearch).
        // THE PANEL OPENS FIRST: a hidden panel opens fresh (OpenFresh), which puts every filter back to its default,
        // "Current workspace" included, so filters let through before it were reset again and the task stayed hidden
        // (review of task acd76fbe). Let through after the open, they hold for the Refresh below.
        // His touch (Deskbar task acca670c): stamped quietly (TaskService.Opened has why), so the Refresh below draws it.
        tasks.Opened(id);
        selection.Select(id);
        Show();
        LetPastFilters(id);
        RevealPastSearch(id);
        // Open starts a hidden window at the default view (no thread open); the task's own thread opens after it.
        expanded.Add(id);
        window.PaintSelection(selection.Current);
        Refresh();
        window.ScrollToSelected();
    }

    /// <summary>
    /// The toolbar's Stats switch and `tasks-window stats` (task 521d2b07; spec
    /// docs/superpowers/specs/2026-11-25-task-stats-design.md): the panel opens if it was hidden, then shows the Stats view
    /// in place of the List or the Matrix. Opened fresh first, so the fresh open's reset does not undo it.
    /// </summary>
    public void ShowStats()
    {
        if (!IsOpen) Show();
        // Another view: the lines he closed in the one he leaves go (task 0469ea9b, TasksBoard.LineHold.cs).
        if (!statsShown) EndPendingCloses();
        statsShown = true;
        Refresh();
    }

    /// <summary>
    /// A task's line in the Stats view, the "link to each task" Petre asked for: the panel leaves Stats and shows that
    /// task, picked, scrolled to and opened to its thread (ShowTask). A task the filters in force would hide is let
    /// through first: the status filter becomes the one that lists it (Closed for a closed task, Snoozed for a snoozed
    /// one, Open otherwise, unless the one in force already shows it), and a workspace, assignee or goal filter that
    /// leaves it out goes back to all. The search and "Claude working" are ShowTask's own business (RevealPastSearch).
    /// </summary>
    public void OpenFromStats(Guid id)
    {
        // With the Inbox's "Open in windows" ticked (task 2d8215a1) the task opens in its own window and Stats stays on
        // show, so the next line can be opened from the same place.
        if (OpensTasksInWindows)
        {
            OpenTask(id);
            return;
        }
        statsShown = false;
        ShowTask(id);
    }

    /// <summary>
    /// A subtask's way to its parent (task 54b39c4c; Petre: "subtask should show its parent and have a way to open the
    /// parent easily"): the "Subtask of" link at the top of a subtask's open thread, and "Open parent" in the line's menu
    /// here and on the bar. The parent is shown the way a Stats line's task is (ShowTask): picked, scrolled
    /// to, its thread open, and let through any filter that would hide it, since Petre asked for that very task. With the
    /// Inbox's "Open in windows" ticked (task 2d8215a1) the parent opens in its own window instead (OpenTask), unless
    /// the panel shows a page right now (one opened by "Show in the tasks panel", or before the box was ticked): that
    /// page's subtasks and links open as pages, so its parent does too, and back from it still pops the page stack.
    /// </summary>
    public void OpenParent(Guid parentId)
    {
        if (PanelPageShown) ShowTask(parentId);
        else OpenTask(parentId);
    }

    // A LINK IN A TASK'S TEXT (task 26f15d70, Petre: "when opening links from the tasks, they should be opened in the
    // task's workspace"). The panel shows the tasks of every workspace, so a link on a Services task clicked while Petre
    // stands in Deskbar used to open on Deskbar, among that workspace's windows. Now the click goes to the task's
    // workspace first, the switch a click on the task's line makes, and only then opens the link.
    //
    // Why switch-then-open rather than a new browser window started in the background (what `deskbar.cmd open` does for
    // a session in a background workspace, RemoteControl.Open): this is Petre's own click, so he wants to see the page,
    // and a page opened somewhere he is not looking would look like a click that did nothing. Once his desktop is the
    // task's, OpenUri opens it there: a browser window already on that desktop takes the link as a tab, so the workspace
    // does not gain a browser window per click. When the desktop has none, Edge does NOT open one there: it put the link
    // in its last active window on another desktop and Windows followed it (Deskbar task 18f7e775, measured). So the App's
    // OpenUri starts a new browser window then (WorkspaceManager.OpenLinkHere). A file link's program or Explorer window
    // opens on the desktop in front.
    //
    // Stays as before when there is nowhere to go: a note on no workspace, or a task already in the current workspace. A
    // switch that fails (the workspace's desktop was lost, say) is said on the problem line, and the link still opens
    // where Petre is, since a link that opens on the wrong desktop is better than one that does not open at all.
    //
    // A LINK IN A TASK WINDOW (Deskbar task ffb4737e, Petre: "opening a link from this window which was upgraded to its own
    // workspace, should open the link in the current workspace"). The rule above was made for the tasks panel, which is
    // pinned to every desktop and lists every workspace's tasks. A task window lives on one desktop: it opens on its
    // task's workspace (task 6fd73502), so there the two rules agree, but "Break out to a new workspace" (task 5cdf68d4)
    // or a drag can put it in a workspace of its own, and a click in it then went back to the task's workspace and left
    // the window behind. So a click in a task window (`host`) opens the link where Petre is, with no switch: a window he
    // can click is on the desktop in front, whatever workspace that is, named or not. Not read from the window's
    // desktop, which the placement cache may remember from before a drag in Task View (review of this change). A
    // window pinned to every desktop is in front everywhere, so it says nothing about where the link belongs: it goes
    // to the task's workspace, as the panel (pinned the same way) does. `host` is None for the panel.
    //
    // A LINK CLICKED WHILE STANDING IN A THROWAWAY (Deskbar task 54daae76, Petre: "if i've broken out to a new temporary
    // workspace, links in the inbox strip chat should open in that breakout workspace"). A break-out, a task's own
    // workspace or a link's workspace (Workspace.BrokenOut, until renamed) is where he went to focus on one thing, and the
    // panel's rule took every link back to the task's workspace, away from the windows he had just broken out. So while
    // the workspace in front is a throwaway (WorkspaceManager.InThrowaway), a link opens there with no switch, from the
    // panel and from a pinned task window alike, whichever task the link is on: the request names no task, only the
    // breakout. OpenUri then starts a browser window on this desktop when it has none (OpenLinkHere), as for a task window.
    void OpenLink(Guid id, Uri uri) => OpenLink(id, uri, Maybe<WindowHandle>.None);

    void OpenLink(Guid id, Uri uri, Maybe<WindowHandle> host)
    {
        // A TASK LINK (task 5016d533, TaskLink): https://deskbar.app/task#<id> in a task's text, pasted from a pull request
        // or written by a session, opens that task here, in its window, as the link does from a browser. Going out to the
        // browser and back through the deskbar: protocol would end in the same window, after a browser tab and its
        // prompt. No workspace switch: the task window comes to the desktop in front (OpenWindow). A task this board
        // does not have (one on another PC's board) is said on the problem line.
        if (TaskLink.TaskIdOf(uri.OriginalString) is { HasValue: true } linked)
        {
            // Not on this board: say why in words that name the way to this PC's own task (TaskLink.NotOnThisPcLine).
            Report(tasks.Board.Find(linked.Value)
                .MapError(e => e.StartsWith(TaskBoard.NoTaskText, StringComparison.Ordinal) ? TaskLink.NotOnThisPcLine(linked.Value) : e)
                .Bind(task => OpenWindow(task.Id)));
            return;
        }

        var task = tasks.Board.Tasks.TryFirst(t => t.Id == id);
        // A click in an unpinned task window stays where Petre is (A LINK IN A TASK WINDOW above); otherwise the task's.
        var inWindow = host.HasValue && !manager.IsPinned(host.Value);
        // Standing in a throwaway, the link stays there too (A LINK CLICKED WHILE STANDING IN A THROWAWAY above).
        var inThrowaway = manager.InThrowaway;
        var target = inWindow || inThrowaway ? Maybe<Guid>.None : task.Bind(t => t.WorkspaceId);
        var standing = manager.CurrentWorkspaceId;
        var elsewhere = target.HasValue && standing.Map(current => current != target.Value).GetValueOrDefault(true);
        var switched = elsewhere ? Report(manager.Switch(target.Value), id) : Result.Success();
        // MEASURED, NOT GUESSED (task 26f15d70, second report): a link on a Deskbar task, clicked while Petre stood in GPH,
        // opened in Personal, and the trace could only show "arrived Personal (was GPH)" with nothing naming the click.
        // So every task link says here which task it was on, that task's workspace, where Petre stood, whether a switch
        // was asked for and how it went. With the "arrived" lines around it (WorkspaceManager.OnDesktopChanged) a wrong landing
        // names its cause: the wrong task, the wrong workspace, a refused switch, or something after the switch moving the desktop.
        ClickTrace.Write($"task link {uri.Host}{uri.AbsolutePath}: task {id.ToString()[..8]} " +
                         $"\"{task.Map(t => t.Title).GetValueOrDefault("(not on the board)")}\" on {NameOf(task.Bind(t => t.WorkspaceId))}" +
                         (inWindow ? ", clicked in its window" : host.HasValue ? ", clicked in its pinned window" : "") + ", " +
                         $"standing in {NameOf(standing)}{(inThrowaway ? " (a throwaway, the link stays)" : "")}, " +
                         (elsewhere ? $"switch {(switched.IsSuccess ? "ok" : "refused: " + switched.Error)}" : "no switch"));
        OpenUri(uri);
    }

    // "Open in a new workspace" on a web link's hover button (Deskbar task 05724df6). The window the link sits in goes
    // along when it is one of this board's task windows: that is "this task window" of the request. The tasks panel is
    // pinned to every desktop, so a link read there needs nothing moved; the panel is in the new workspace anyway. The
    // workspace takes the task's title (the link's own task; a comment's link on a subtask names the subtask).
    void OpenLinkInNewWorkspace(Guid id, Uri uri, nint host)
    {
        var title = tasks.Board.Tasks.TryFirst(t => t.Id == id).Map(t => t.Title).GetValueOrDefault("");
        var companion = taskWindows.Values.Any(w => w.EnsureHandle() == host)
            ? Maybe.From(new WindowHandle(host))
            : Maybe<WindowHandle>.None;
        ClickTrace.Write($"task link in new workspace {uri.Host}{uri.AbsolutePath}: task {id.ToString()[..8]}, " +
                         $"companion {(companion.HasValue ? $"0x{host:X}" : "none")}");
        Report(OpenInOwnWorkspace is { } open
            ? open(title, companion, uri)
            : Result.Failure("Opening a link in a new workspace is not available here."), id);
    }

    // A command's Run button (Deskbar task 5b367f87; CommandRun in Core has the story). The terminal opens at once; when
    // the command ends its output is posted as Petre's comment on the task, as if he had pasted it, so it reaches the
    // session the way any reply does (Comment, the usage reserve's question included). A window that will not open says
    // why on the task's line.
    void RunCommand(Guid id, CommandToRun run)
    {
        ClickTrace.Write($"task command run: task {id.ToString()[..8]}, {CommandRun.NameOf(run.Shell)}, {run.Command.Length} characters");
        var started = RunCommandIn is { } runIn
            ? runIn(id, run)
            : Result.Failure<IObservable<string>>("Running a command is not available here.");
        started.Tap(ended => ended.Subscribe(
            reply => OnUiThread(() => Comment(id, reply)),
            e => ClickTrace.Write($"task command run on {id.ToString()[..8]} ended without a reply: {e.Message}")));
        Report(started.Map(_ => true), id);
    }

    // A workspace's name for the link trace, "none" for no workspace and the id for one that is gone.
    string NameOf(Maybe<Guid> workspace) =>
        workspace.Match(
            id => manager.State.Workspaces.TryFirst(w => w.Id == id).Map(w => w.Name).GetValueOrDefault(id.ToString()[..8]),
            () => "none");

    // Every filter that would hide the task is let through: the status filter switches to one that lists it, and the
    // workspace, assignee and goal filters go back to all. Nothing is drawn here; the caller's redraw shows the change.
    void LetPastFilters(Guid id) =>
        tasks.Board.Tasks.TryFirst(t => t.Id == id).Tap(task =>
        {
            // A closed task the search lists by its "Closed" tick is on the list already (Deskbar task 43592bc5): switching to
            // the Closed filter would take the open matches away around it.
            var listedBySearch = task.Status == TaskStatus.Closed && SearchesClosed && search.Admits(task);
            // Unless it is older than the closed ones drawn beside open tasks (TaskViews.ClosedBesideOpen): with no line on the
            // list nothing would open, so then it is the Closed filter, which lists them all (review finding).
            var pastTheCap = task.Status == TaskStatus.Closed && (listedBySearch || filter == TaskFilter.OpenAndClosed)
                && !TaskViews.LatestClosed(TaskViews.Grouped(new TaskBoard(tasks.Board.Tasks.Where(search.Admits).ToArray()), TaskFilter.Closed, Resolve(where)))
                    .Groups.Any(g => g.Tasks.Any(t => t.Id == id));
            if (pastTheCap || (!listedBySearch && !TaskViews.Lists(filter, task))) filter = TaskViews.FilterListing(task);
            if (!Resolve(where).Admits(task)) where = TaskWorkspaceFilter.All;
            if (!assigneeFilter.Admits(task)) assigneeFilter = TaskAssigneeFilter.All;
            if (goals is not null && !goalFilter.Admits(task, goals.Board)) goalFilter = TaskGoalFilter.All;
            if (!HostFilter.Admits(hostFilter, task)) hostFilter = Maybe<Machine>.None;
            if (!PersonFilter.Admits(personFilter, task)) personFilter = Maybe<string>.None;
        });

    // THE TASK PETRE CLICKED ON THE BAR IS ON SCREEN (Task 7 review, ruling on ShowTask). On an open panel the search and
    // the Claude working chip stay as they were, and either could hide the very task asked for, so the one that hides it
    // is cleared: the search (emptied in the box too, TasksWindow.ClearSearch) when it does not admit the task, the chip
    // when the task has no live session. The status, workspace, goal and assignee filters are LetPastFilters' business
    // (task acd76fbe; they used to keep their behaviour, as first ruled). On a hidden panel this is moot, since OpenFresh
    // resets everything anyway.
    void RevealPastSearch(Guid id)
    {
        var task = tasks.Board.Tasks.TryFirst(t => t.Id == id);
        if (task.HasNoValue) return;
        if (!search.Admits(task.Value))
        {
            // The controller's search first, so the TextChanged the box raises finds nothing to change (Search).
            search = TaskSearch.None;
            window.ClearSearch();
        }
        if (!ClaudeWorking.Admits(claudeFilter, task.Value, Busy)) KeepClaudeFilter(ClaudeSessionFilter.Off);
        if (!WaitingForMergeOnly.Admits(waitingForMerge, task.Value, MarkWaitsForMerge)) KeepWaitingForMerge(false);
        if (!HostFilter.Admits(hostFilter, task.Value)) hostFilter = Maybe<Machine>.None;
        if (!PersonFilter.Admits(personFilter, task.Value)) personFilter = Maybe<string>.None;
    }

    /// <summary>A line's click (see the header). The window stays open; a refusal shows on its problem line.</summary>
    public Result Go(Guid id)
    {
        var task = tasks.Board.Tasks.TryFirst(t => t.Id == id);
        if (task.HasNoValue) return Report(Result.Failure($"No task with id {id}"));
        // The click picks the task, in both views (ruling 21), whether or not it has anywhere to go.
        selection.Select(id);
        if (!task.Value.IsClaudes && task.Value.WorkspaceId.HasNoValue)
        {
            ToggleThread(id);
            return Report(Result.Success(), id);
        }
        return Report(goTo(task.Value), id);
    }

    // WHICH TRANSCRIPT A TASK'S PAGE READS (ClaudeChatSource.Choose): one session of the task, by the thread's own states.
    // Resolved on the UI thread, since the states come from the same list the thread draws.
    ChatSource ChatSourceOf(Guid id)
    {
        // The manager's page (task 6c4c067f) follows the manager's transcript under ManagerSession.PageId, no task's id.
        if (id == ManagerSession.PageId) return ManagerChat?.Invoke() ?? ChatSource.Nothing;
        if (transcriptOf is not { } pathOf || tasks.Board.Tasks.TryFirst(t => t.Id == id) is not { HasValue: true } found) return ChatSource.Nothing;
        var states = sessionsOf(found.Value).ToDictionary(s => s.Id, s => s.State);
        // The thread goes along so the page follows the session that last wrote on it, the one a comment reaches (SessionRank).
        var chosen = ClaudeChatSource.Choose(found.Value.Sessions, s => states.GetValueOrDefault(s.Id, SessionState.Ended), pathOf, found.Value.Comments);
        // A SESSION ON ITS WAY TO A SERVER (Deskbar task 2c5aea16, 2026-12-13). SessionMover names the server on the session's
        // entries before its resume is sent (TaskService.MovedTo), so from then on TranscriptOf answers None for it and Choose
        // calls the source Expired with that Host, while every step so far ran on the machine it left and its transcript is
        // still there. Until the server starts it (HostedStarts.ResumeTarget, None once it joins there or the restart is given
        // up and put back), the page reads that transcript, and its last line says the session is moving and why it has not
        // started (ChatSource.Moving, MoveRefusal), never that it ran there.
        var moving = chosen.Kind == ChatSourceKind.Expired && chosen.Host.HasValue
            // Only while the session names the restart's TARGET: a move away from a server holds the task as well, while its
            // session still names the server it leaves (review), and that is not where it is going.
            && (MoveTarget?.Invoke(id) ?? Maybe<Guid>.None) == chosen.Host;
        if (moving) chosen = StepsBeforeMove(found.Value, chosen.Host.Value, pathOf)
            .Map(before => new ChatSource(ChatSourceKind.Ended, before.Path, before.SessionId) { Host = chosen.Host })
            .GetValueOrDefault(chosen);
        // "Asleep, a comment wakes it" only where that is so (task 94b4a204, review finding): the session list says Ended,
        // which means resumable (its folder and transcript there; one whose folder is gone is Expired by the list, while
        // Choose still finds its file and calls it Ended), and Deskbar reads the list at all (knowsActivity: with the Claude
        // feature off CommentWaker takes no comment to any session). Elsewhere the page keeps "Session ended".
        return chosen with
        {
            // Never one that moved to another task (ChatSource.Until, Deskbar task 7aeaa377): a comment does not go to it.
            // Nor one on its way to a server: a comment waits for the move (CommentWaker.Moving).
            Wakes = !moving && chosen.Kind == ChatSourceKind.Ended && chosen.Until.HasNoValue && knowsActivity() && chosen.SessionId is { } sid
                && states.GetValueOrDefault(sid) == SessionState.Ended,
            // Where a session that moved on went (Deskbar task 3dba7cb0): the page's last line names and links that task.
            MovedToLink = chosen.Until.HasValue && chosen.SessionId is { } movedId
                ? tasks.Board.MovedTo(id, movedId).Map(TaskService.LinkTo)
                : Maybe<string>.None,
            // The machine an Expired source's session ran on (ChatSource.Host, Deskbar task 8a0fc428): the page names it,
            // as the server chips do, instead of calling a record on another PC expired.
            HostName = chosen.Host.Map(MachineName),
            // A session still on its way to that server (see above): it has not run there yet, so the page must not say it did.
            Moving = moving,
            MoveRefusal = moving ? MoveRefusal?.Invoke(id) ?? Maybe<string>.None : Maybe<string>.None,
        };
    }

    // The steps a session moving to `host` took before it left (see ChatSourceOf): the transcript of the task's newest
    // session named for that server, looked up as this PC's own (TranscriptOf answers None for a hosted session without
    // looking). Only while a move is under way, so the lookup's cost (a cached path, or at most one sweep per 30 s) is
    // paid only then. None when this PC has no transcript of it, as for a move from one server to another.
    static Maybe<(string Path, string SessionId)> StepsBeforeMove(TaskItem task, Guid host, Func<TaskSession, Maybe<string>> pathOf) =>
        task.Sessions.Where(s => !s.Replaced && s.Host == host)
            .OrderByDescending(s => s.Joined)
            .Select(s => pathOf(s with { Host = Maybe<Guid>.None }).Map(path => (Path: path, SessionId: s.Id)))
            .TryFirst(found => found.HasValue)
            .Bind(found => found);
    /// <summary>
    /// A session's Open in the thread (see the header): what going to that session does, through `openSession`. The
    /// task is picked, as a click on its line picks it; a refusal shows on the problem line.
    /// </summary>
    public Result OpenSession(Guid id, string sessionId)
    {
        if (openSession is null) return Report(Result.Failure("Sessions cannot be opened in this copy"));
        var task = tasks.Board.Tasks.TryFirst(t => t.Id == id);
        if (task.HasNoValue) return Report(Result.Failure($"No task with id {id}"));
        selection.Select(id);
        return Report(openSession(task.Value, sessionId), id);
    }

    // A session line's Compact or Clear (task 3cd6deba): the task as the board has it now, the step, a refusal reported
    // on the task's line. The task is not picked: the button sits inside its open thread, which is picked already.
    Result SessionStep(Guid id, string sessionId, Func<TaskItem, string, Result> step) =>
        Report(tasks.Board.Tasks.TryFirst(t => t.Id == id).ToResult($"No task with id {id}").Bind(task => step(task, sessionId)), id);

    /// <summary>
    /// Closes the task at once, keeping its line in place with Undo for the undo window (see the header). A task Claude is
    /// still working on (task 37cd7081, TaskBoard.ClaudeStillWorking) is not closed: the window opens its stop menu, whose
    /// "Stop Claude and close" comes back here with <paramref name="stopClaude"/>, through the App's StopAndClose. A task
    /// that is not finished (task 579f2e4c, TaskService.Unfinished: it still asks something or has a live session, and its
    /// work is not merged) is not closed either: the window opens the "Close anyway" menu, which comes back here with
    /// <paramref name="anyway"/>.
    /// </summary>
    public Result Close(Guid id, bool stopClaude = false, bool anyway = false)
    {
        if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == id) is not { IsOpen: true } task) return Report(tasks.Close(id), id);
        // OPEN SUBTASKS FIRST (task 452487b4): neither menu below gets past them ("Stop Claude and close" and "Close anyway"
        // are both refused for a parent with an open subtask), so the refusal, naming the subtask, comes straight away on
        // the line instead of a menu whose every item is then refused. The board's own Close checks them first too.
        // Done subtasks close with it and hold nothing (TaskBoard.CloseHeldBy, task a718f630).
        if (tasks.Board.CloseHeldByCount(id) > 0) return Report(tasks.Close(id), id);
        if (!stopClaude && TaskBoard.ClaudeStillWorking(task))
        {
            window.OpenStopClaudeMenu(id);
            return Result.Success();
        }
        if (!stopClaude && !anyway && tasks.Unfinished(task))
        {
            window.OpenUnfinishedMenu(id, TaskViews.UnfinishedHeader(task));
            return Result.Success();
        }
        // Pending before Close pulses Changed, so the redraw that pulse causes already draws the line struck through.
        // THE THREAD FOLDS WITH THE CLOSE (task 44605767, Petre: "after i close the task, i can't close its details"). A
        // line in its undo window takes no click but Undo's (TasksWindow.ListLine's Click), so a thread left open under it
        // could not be folded by the click that folds every other thread, and it hung there, dimmed, until the line left.
        // A closed task's thread is done with, so the close folds it, and in the same step, before the pulse's redraw, so
        // it is never drawn open under a struck line. Undo opens it again when it was open (Ruling 31: exactly undo).
        var wasExpanded = expanded.Remove(id);
        pendingCloses[id] = new PendingClose(task.Status, undoTimer(UndoWindow, () => UndoWindowOver(id)))
        {
            Question = task.Question,
            Selected = selection.IsSelected(id),
            Expanded = wasExpanded,
            Carried = tasks.Board.CarriedSubtasks(id),
        };
        var closed = !stopClaude ? tasks.Close(id, anyway: anyway)
            : stopClaudeAndClose is { } stop ? stop(task)
            : tasks.Close(id, stoppingClaude: true);
        // A refused close leaves the task open, so its thread stays as it was too (added back before Forget's redraw).
        return Report(closed.TapError(_ =>
        {
            if (wasExpanded) expanded.Add(id);
            Forget(id);
        }), id);
    }

    /// <summary>
    /// Undo on a line just closed, by the bar's rule (FloatingBar.UndoClose), so the two Undos agree: exactly undo
    /// (Ruling 31). The task comes back with the status it had before the close and, when it waited on Petre, its
    /// question, in its place (TaskBoard.UndoClose), and selected again if it was the task selected.
    /// </summary>
    public Result Undo(Guid id)
    {
        if (!pendingCloses.Remove(id, out var pending)) return Report(Result.Failure("Nothing to undo"));
        pending.Timer.Dispose();
        // The thread the close folded opens again, before UndoClose's pulse redraws (task 44605767, see Close).
        if (pending.Expanded) expanded.Add(id);
        var back = tasks.UndoClose(id, pending.Was, pending.Question, pending.Carried);
        if (back.IsSuccess && pending.Selected) selection.Select(id);
        // SetStatus pulses Changed, which redraws; a refusal (the task is gone) still needs the line taken away.
        if (back.IsFailure) Refresh();
        return Report(back, id);
    }

    public Result Reopen(Guid id) => Report(Moving(() => tasks.Reopen(id)), id);

    public Result SetStatus(Guid id, TaskStatus status) => Report(Moving(() => tasks.SetStatus(id, status)), id);

    public Result Rename(Guid id, string title) => Report(tasks.Rename(id, title), id);

    /// <summary>
    /// Edit in the window (Ruling 58): the title and the description together. The title first: a refused one (empty) stops
    /// there and the description is left alone, so a failed save changes nothing. A title that is the same is not renamed
    /// again, and a description that is the same saves nothing (TaskService.Describe).
    /// </summary>
    public Result Edit(Guid id, string title, string description) =>
        Report(tasks.Board.Tasks.TryFirst(t => t.Id == id).Match(
            task => (title.Trim() == task.Title ? Result.Success() : tasks.Rename(id, title)).Bind(() => tasks.Describe(id, description)),
            () => Result.Failure($"No task with id {id}")), id);

    /// <summary>One of HIS comments rewritten (Ruling 58); a session's is refused by the board.</summary>
    public Result EditComment(Guid comment, string markdown) => Report(tasks.EditComment(comment, markdown), TaskOfComment(comment));

    /// <summary>Ruling 62: Petre settles any comment from its button (or brings a settled one back); kept either way.</summary>
    public Result SettleComment(Guid comment, bool settle) => Report(tasks.SettleComment(comment, settle), TaskOfComment(comment));

    public Result MoveTo(Guid id, Maybe<Guid> workspace) => Report(Moving(() => tasks.MoveTo(id, workspace)), id);

    /// <summary>
    /// "Move to …" or "Keep it here" under Deskbar's move offer (Deskbar task bfa53bb3, TaskService.AnswerMoveOffer). A
    /// move goes through Moving, as the Move menu's does, so the line keeps its place while the panel redraws it elsewhere.
    /// </summary>
    // A move to a workspace deleted since the offer is refused (review finding 3): the task would land on a dead id, and
    // the next prune would leave it on no workspace at all. Keep it here still works.
    public Result AnswerMoveOffer(Guid comment, bool move) =>
        Report(tasks.Board.OpenMoveOffer(comment)
            .Ensure(open => !move || manager.State.Workspaces.Any(w => w.Id == open.To), "That workspace no longer exists")
            .Bind(open => move
                ? Moving(() => tasks.AnswerMoveOffer(comment, true, NameOf(open.To)))
                : tasks.AnswerMoveOffer(comment, false, NameOf(open.To))), TaskOfComment(comment));

    /// <summary>
    /// The "Assign to" menu (Ruling 57): hands the task to Petre or to Claude. Only here and in `task assign`, never on
    /// the bar. Nothing else about the task changes, so its line keeps its place.
    /// </summary>
    public Result Assign(Guid id, Assignee who) => Report(Moving(() => tasks.Assign(id, who)), id);

    /// <summary>A toggle on a line: the flag on or off; the task goes to the top of the quadrant it lands in.</summary>
    public Result SetFlag(Guid id, TaskFlag flag, bool on) => Report(Moving(() => tasks.SetFlag(id, flag, on)), id);

    // SNOOZE (task 6da8d7eb; TaskSnooze.cs has the four lengths): the line's snooze button and its "⋯" menu. The end is
    // worked out on the LOCAL clock, so "Tomorrow" and "Monday" mean 09:00 where Petre is; the service stores it as an
    // instant. A refusal (a task waiting on him, a closed one) shows on the problem line like any other.
    public Result Snooze(Guid id, SnoozeChoice choice) =>
        Report(Moving(() => tasks.Snooze(id, TaskSnooze.Until(choice, now().ToLocalTime(), TimeZoneInfo.Local.GetUtcOffset))), id);

    // "Wake now" on a recurring task between runs RUNS it (task 0b78269e, spec "Wake now"): ending the sleep alone would
    // leave a task awake with nothing working on it, which is not what the words promise. RecurringRunner.RunNow starts the
    // run quietly and moves the task on exactly as a due run does. Any other snoozed task just wakes.
    // Inside the usage reserve the run asks first (task 7b445bda, Core's ReserveAsk), BEFORE Moving: the box's own message
    // loop would otherwise run with the held list's arrangement taken from the board, so other tasks' changes redrew it
    // under his pointer while he read the question. No runs nothing and says so on the line.
    public Result Wake(Guid id) =>
        runNow is { } run && tasks.Board.Tasks.Any(t => t.Id == id && t.IsBetweenRuns)
            ? Report(goPastReserve(id, OwnWork.RunNow) ? Moving(() => run(id)) : Result.Failure(NotPastReserve), id)
            : Report(Moving(() => tasks.Wake(id)), id);

    // PIN TO TOP (task be98c892; TaskBoard.PinOnTop): the line menu's "Pin to top" and "Unpin". One of Petre's own moves,
    // so a held list redraws with the line in its new place at once (Moving). A refusal (pinning a closed task) shows on
    // the problem line like any other.
    public Result PinOnTop(Guid id, bool on) => Report(Moving(() => tasks.PinOnTop(id, on)), id);

    // PRIORITY (Deskbar task 861bbb5a; TaskBoard.SetPriority): the page's "Priority" checkbox and the line menu's item. The
    // line does not move, so no Moving; its session goes past the queue's holds from the next poll (ClaudeSessions.Priority.cs).
    public Result SetPriority(Guid id, bool on) => Report(tasks.SetPriority(id, on), id);

    // EVERGREEN (Deskbar task 8e5b3ab2; TaskBoard.SetEvergreen): the page's "Evergreen" checkbox and the line menu's item. A
    // Done task marked evergreen goes back In progress; the line's ticks and "Close when finished" go while it is set.
    public Result SetEvergreen(Guid id, bool on) => Report(tasks.SetEvergreen(id, on), id);

    /// <summary>
    /// The "Repeat" submenu's one entry point (task 0b78269e): <paramref name="words"/> are what `task repeat &lt;id&gt;`
    /// takes, a schedule text, Custom…'s line (with `--model`, `--folder`) or "off". Parsed by the same parser as the
    /// control pipe (TaskRepeats.ParseRequest). A repeat names its folder with `--folder`, else a task that already
    /// repeats keeps its folder while it exists, else the Start Claude folder
    /// pick answers (one known folder at once, otherwise its list opens and the repeat is set when one is chosen); the
    /// repo is stored, not a worktree (ClaudeStart.RepoOf). A refusal shows on the problem line.
    /// </summary>
    public Result Repeat(Guid id, string words) =>
        Report(tasks.Board.Tasks.TryFirst(t => t.Id == id).ToResult($"No task with id {id}")
            .Bind(task => TaskRepeats.ParseRequest(words.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Bind(request => request is RepeatRequest.Set set ? SetRepeat(task, set) : tasks.ClearRepeat(id))), id);

    // CHANGING A REPEAT KEEPS WHAT WAS NOT SAID (task 0b78269e, final review, item 4), the same rule as the control pipe's
    // ApplyRepeat in Core. On a task that already repeats, words without --model keep the current repeat's model, and
    // words without --folder keep its folder while that folder exists (FolderExists), so picking "Every hour" on a haiku
    // repeat stays haiku and asks for no folder. Only a first repeat, or a folder that has gone, falls back to
    // TaskRepeat.DefaultModel and the folder pick.
    Result SetRepeat(TaskItem task, RepeatRequest.Set set)
    {
        var model = set.Model.Or(() => task.Repeat.Map(r => r.Model)).GetValueOrDefault(TaskRepeat.DefaultModel);
        // Applies without reporting: Repeat reports once, whichever way the folder arrived (review fix, task 0b78269e).
        Result Apply(string folder) =>
            tasks.SetRepeat(task.Id, new TaskRepeat(set.Schedule, model, ClaudeStart.RepoOf(folder)));
        if (set.Folder.Or(() => task.Repeat.Map(r => r.Folder).Where(FolderExists)).TryGetValue(out var named)) return Apply(named);
        if (pickFolder is null) return Result.Failure("No folder is known for this task; give --folder <path>");
        // The pick answers at once with one known folder (its result goes back to Repeat, which reports it once), or opens
        // a list and answers later, from a click; that late answer has no caller to report for it, so it reports itself.
        // Reporting the synchronous answer here too would be drowned by Repeat's own Report of a Success.
        var asking = true;
        Result? answered = null;
        pickFolder(task, folder =>
        {
            var result = Apply(folder);
            if (asking) answered = result;
            else Report(result, task.Id);
        });
        asking = false;
        return answered ?? Result.Success();
    }

    /// <summary>A drop: the task goes to that place in that quadrant, taking its flags (TaskBoard.Place).</summary>
    public Result Place(Guid id, Quadrant quadrant, TaskPlace place) => Report(Moving(() => tasks.Place(id, quadrant, place)), id);

    /// <summary>
    /// The "Goal" menu: links the task to an open goal, or (none) unlinks it, through GoalService.LinkTask. Flags, rank
    /// and status stay as they are, so the line does not move.
    /// </summary>
    public Result SetGoal(Guid id, Maybe<Guid> goal) =>
        Report(Moving(() => goals is { } service ? service.LinkTask(id, goal) : Result.Failure("Goals are not available")), id);

    public Result Delete(Guid id)
    {
        expanded.Remove(id);
        // A recording of this task playing from its chip holds its WAV open, and the delete removes the task's
        // task-audio folder: the player lets go first (voice notes).
        Voice.VoiceNotes.ReleaseTask(id);
        return Report(tasks.Delete(id), id);
    }

    /// <summary>
    /// One of Petre's notes, in the backlog, where the new-task window's chip says, with the flags its toggles say (Ruling
    /// 37): it lands at the top of that quadrant. <paramref name="describe"/>, when the window holds a description or pictures, writes them
    /// under the new task's id and answers its description (TaskService.AddNote); a failure there adds nothing and shows
    /// on the problem line like any other refusal. <paramref name="added"/>, when given, is run with the new task's id
    /// once it is shown: the window's "Add and start Claude" (task 3c40dec9, AddNoteAndStartClaude) hands the note to
    /// Claude through it. Shown (picked, past the search, glowing) only while the panel is open: the new-task window
    /// outlives a closed panel, and a panel nobody sees must not lose its search and selection to it (it opens fresh
    /// anyway, OpenFresh).
    /// </summary>
    public Result AddNote(string title, Maybe<Guid> workspace, Quadrant quadrant = Quadrant.IV, Maybe<Guid> parent = default,
        Func<Guid, Result<string>>? describe = null, Action<Guid>? added = null, bool show = true) =>
        Report((describe is null
            ? tasks.AddNote(title, workspace, quadrant, parent)
            : tasks.AddNote(title, workspace, quadrant, parent, describe))
            .Tap(task => { if (show && window.IsOpen) ShowAdded(task.Id); })
            .Tap(task => added?.Invoke(task.Id))
            .Bind(_ => Result.Success()));

    /// <summary>
    /// "+ New" (Inbox), "+ Add" (List) and Shift+N: the new-task window (AddTaskWindow). One at a time: one already open is
    /// brought forward. A new one shows the draft the last one left, or else where a task would go now (the filtered
    /// workspace, or the one in front: DefaultAddTarget) with the Matrix's active cell as its flags in the Matrix and
    /// none elsewhere. A workspace picked by hand stays, in the open window and in the draft; one that was only the
    /// default follows the workspace in front, at each open (task 701c71a8's rule for the bar's box). It opens on the desktop in front, and comes to it again when it was left on another, without ever
    /// taking Petre to another desktop: BringTaskWindowForward with no workspace (App.BringTaskWindowHere) moves it here
    /// and raises it, the path task windows take. None (the tests): it activates where it is.
    /// </summary>
    public void OpenAddTask()
    {
        if (shutDown) return;
        if (addTaskWindow is { } open) open.FollowDefault(DefaultAddTarget());
        if (addTaskWindow is not { } shown)
        {
            shown = new AddTaskWindow { StateDir = window.StateDir, Now = window.Now, OpenPendingImage = window.OpenPendingImage, Quiet = window.Quiet };
            shown.Actions = actions;
            // Read whenever the window needs them (its chip's menu, an add), so a workspace renamed or removed meanwhile
            // shows as it is now.
            shown.Places = () => WorkspaceChipMenu.Entries(manager.State, withNone: true, tasks: tasks.Board.Tasks);
            shown.Start(DefaultAddTarget(), window.MatrixShown ? window.ActiveCell : Quadrant.IV, addDraft);
            var opened = shown;
            shown.Leaving = draft =>
            {
                if (addTaskWindow == opened) addTaskWindow = null;
                addDraft = draft;
                if (opened.RestoreBounds is { IsEmpty: false } bounds) addTaskSize = bounds.Size;
            };
            addTaskWindow = shown;
            shown.Open(addTaskSize);
        }
        if (BringTaskWindowForward is { } bring) bring(shown.EnsureHandle(), Maybe<Guid>.None);
        else shown.ActivateHere();
    }

    // ADD AND START CLAUDE (task 3c40dec9; Petre: "when adding a task, have a button to start immediately with claude").
    // The new-task window's "Add and start Claude" (the panel's add box's button and Enter until that box went): the note
    // is added as a plain add adds it, then handed to "Start Claude on this" (`startClaude`, the App's
    // ClaudeTaskActions.Offer), so the one folder starts at once and several open the pick list, with every refusal that
    // item has. Queued on the panel's thread rather than run inside the click, so the window has closed before Offer asks
    // a question or opens its pick list. The add's result, as AddNote answers it: a refused note starts nothing.
    //
    // ON THIS PC (Deskbar task 9f8b98d0; Petre: "give me a checkbox for starting a job on this pc"). With servers paired,
    // placement sends a start to a server first (SessionPlacement, server-first). Ticked, the new task is pinned to this PC
    // before its start is queued, as "Start on ▸ This PC" pins it (TaskService.SetStartOn with "here", which
    // SessionPlacement.WantedFor reads first), so this start and every later one of the task stays here. The pin is set
    // synchronously inside `added`, so it is in the board before the queued start reads it. SetStartOn refuses only a task
    // that is missing or closed, which one made a line earlier is not; should it ever refuse, the start still runs, placed
    // as auto.
    Result AddNoteAndStartClaude(Action<Guid> startClaude, string title, Maybe<Guid> workspace, Quadrant quadrant,
        Func<Guid, Result<string>>? describe, bool onThisPc = false) =>
        // Not selected or scrolled to (show: false, task 7b17a573; Petre: "don't even take me away from my current
        // thread"): the panel stays on the thread he has open, and the bar's "running · pending" chip lists the start (task bb7c200c).
        AddNote(title, workspace, quadrant, describe: describe, show: false,
            added: id =>
            {
                if (onThisPc) Report(tasks.SetStartOn(id, Maybe.From(Core.Remote.SessionHosting.Here)), id);
                window.Dispatcher.BeginInvoke(() => startClaude(id), System.Windows.Threading.DispatcherPriority.Input);
            });

    /// <summary>
    /// A subtask typed into the box in a thread, where "Add subtask" was (task 0eb943d8, Petre: "make it right there, at
    /// the add subtask button", "and then make that same space open and show the subtask"). It goes under the task
    /// <paramref name="lineId"/> names (TaskBoard.SubtaskParentFor: that task, or its parent when it is a subtask itself,
    /// since subtasks are one level deep), on the parent's workspace, as a plain backlog note. Its own thread opens. With
    /// "Subtasks" unticked and the box in the parent's thread, it opens there, in place, as a folded subtask does (Petre:
    /// "let subtasks stay where they are, expand their current place"). Otherwise the thread the box was in closes: the
    /// subtask is drawn right under its parent, so it opens in the space the thread took, and it is picked, glows and is
    /// scrolled to, as any task just added is (ShowAdded).
    /// </summary>
    public Result AddSubtaskInThread(Guid lineId, string title, Func<Guid, Result<string>>? describe, bool inParentThread = false) =>
        Report(tasks.Board.SubtaskParentFor(lineId).ToResult("That task is gone")
            .Bind(parent => describe is null
                ? tasks.AddNote(title, parent.WorkspaceId, Quadrant.IV, parent.Id)
                : tasks.AddNote(title, parent.WorkspaceId, Quadrant.IV, parent.Id, describe))
            .Tap(task =>
            {
                expanded.Add(task.Id);
                // SUBTASKS FOLDED ("Subtasks" unticked), added from the parent's own thread: the new subtask stays where
                // a folded subtask lives, listed in that thread, and opens there in place (Petre: "let subtasks stay
                // where they are, expand their current place"). The thread stays open and the selection is left alone:
                // picking the subtask would unfold it onto a line of its own (TaskViews.FoldSubtasks keeps the selected
                // task), which is the move Petre did not want. Not for a sibling added from a subtask's own line: its
                // parent may be filtered out, with no thread on show to hold the new one (review), so that takes the
                // line path below, which lets it past the filters and picks it.
                // ADDED FROM A SUBTASK'S THREAD INSIDE ITS PARENT'S (task 249a1e8a, `inParentThread`): the subtask line in
                // the parent's thread has Add subtask now, which adds a sibling (subtasks are one level deep). The parent's
                // thread is on show, so the sibling stays in it too and opens there, and the thread the box was in folds,
                // as the thread a box was in does below.
                if (PanelState.HideSubtasks && inParentThread) expanded.Remove(lineId);
                if (PanelState.HideSubtasks && (inParentThread || task.ParentId.Map(p => p == lineId).GetValueOrDefault(false)))
                {
                    Refresh();
                    return;
                }
                // SUBTASKS SHOWN: the new subtask has a line right under its parent. The thread the box was in closes
                // and the subtask opens on that line, in the space the thread took.
                expanded.Remove(lineId);
                // A new backlog note is hidden by the Waiting on you, In progress or Done chip, by an Assigned or goal
                // filter, and so on (review of #567). Opened where the thread was, it must be on the list, so those
                // filters let it through, as a subtask clicked in a thread is let through.
                LetPastFilters(task.Id);
                ShowAdded(task.Id);
            })
            .Bind(_ => Result.Success()), lineId);

    // THE TASK JUST ADDED IS HIGHLIGHTED, as the bar's add box does it (task ee75f046, Petre's "yes" to option 3 of the
    // mockup; TaskGlow has the rest). The add's pulse has already redrawn the panel (tasks.Changed runs Refresh inline).
    // The new task is picked in both views, a search or the Claude working chip that would hide it is cleared
    // (RevealPastSearch, as for a task clicked on the bar), its line glows and the panel scrolls to it.
    void ShowAdded(Guid id)
    {
        selection.Select(id);
        RevealPastSearch(id);
        Refresh();
        window.Glow(id);
        window.ScrollToSelected();
    }

    /// <summary>
    /// A comment from Petre (no session), shown as "you". Its thread stays open to show it. Inside the usage reserve, on a
    /// task whose session it would wake, it asks first (task 7b445bda, Core's ReserveAsk). No posts it HELD (Deskbar task
    /// 3fa342e8): on the task with the Held mark, handed to the session once the limits are back or when he clicks Send now
    /// under it. It used to post nothing and leave the words in the box.
    /// </summary>
    // `stopsTurn` (task 060f6502): posted with "Stop Claude's turn and send now" ticked, so the task's working session is
    // stopped and resumed with it (TaskService.Comment, CommentWaker's STOP AND SEND). A held comment stops nothing: No
    // was his word that it should not spend the reserve now.
    public Result Comment(Guid id, string markdown, bool stopsTurn = false)
    {
        var held = !goPastReserve(id, OwnWork.Comment);
        expanded.Add(id);
        return Report(tasks.Comment(id, Maybe<string>.None, markdown, stopsTurn: stopsTurn && !held, held: held), id);
    }

    /// <summary>
    /// Send now under a comment of his held until the limits are back (Deskbar task 3fa342e8): it goes to the session at
    /// once. Inside the reserve it asks first, as a comment does (OwnWork.SendHeld); No leaves it held.
    /// </summary>
    public Result SendHeldNow(Guid comment) =>
        TaskOfComment(comment) is { } task && !goPastReserve(task, OwnWork.SendHeld)
            ? Report(Result.Failure(NotPastReserve), task)
            : Report(tasks.SendNow(comment), TaskOfComment(comment));

    /// <summary>
    /// An answer button: option <paramref name="index"/> of the question the task waits on, posted as Petre's comment with
    /// the option's exact words. It goes through <see cref="Comment"/>, the road a typed comment takes (this method adds
    /// no comment logic of its own), so the thread opens to show it, the task's session is woken by the same
    /// TaskService.Commented announcement and RepliedTasks sets the question aside as it does for typed words.
    /// <paramref name="drawn"/> is the list the button was drawn from (TaskRowView.QuestionOptions): when the task's options
    /// are no longer exactly it (the session asked again, or the question was answered meanwhile), or the index is outside
    /// it, nothing is sent and the refusal is shown on the line like any other (Report).
    /// </summary>
    public Result AnswerWithOption(Guid id, int index, IReadOnlyList<string> drawn) =>
        tasks.Board.OptionText(id, index, drawn).Match(
            // A question Deskbar acts on itself takes the click first (deskbarAnswer); every other answer is his comment.
            text => deskbarAnswer(id, text).Match(own => Report(own, id), () => Comment(id, text)),
            refusal => Report(Result.Failure(refusal), id));

    public void Dispose()
    {
        disposed = true;
        subscriptions.Dispose();
        pendingCloses.Values.ToList().ForEach(p => p.Timer.Dispose());
        pendingCloses.Clear();
        // An arrival's retry still waiting (TasksBoard.Arrival.cs) ends with the board too.
        EndArrivals();
        // The new-task window goes with the board.
        addTaskWindow?.Close();
    }

    /// <summary>
    /// The app is going away: whether the panel is open is saved FIRST, as it is (an open panel opens again on the next
    /// start, Restore), then the panel gives its strip back for good and the window is closed for good. The app exiting is
    /// not the user closing the panel, so TasksPanel.Shutdown leaves IsShown alone, and the order here keeps the save from
    /// ever reading the window after it has gone.
    /// </summary>
    //
    // EVERY WAY THE APP GOES CALLS THIS FIRST (Task 6 review, Important 1): ExitApp (and so Restart), the in-app update's
    // hand-over and Windows' sign-out or shutdown (SessionEnding), each before Application.Shutdown. That matters
    // because Application.Shutdown closes every window, and a close of this window that is not CloseForGood's is
    // read as the user's Alt+F4 (TasksWindow.OnClosing, ClosePanel, Hide), which saves the panel as closed: an open
    // panel would not come back after a reboot. Once this has run the window is closed for good, so Application's own
    // close of it later finds nothing to do. Safe twice.
    public void Shutdown()
    {
        if (shutDown) return;
        // The open task windows listed as they are now, each on the desktop it sits on, before shutDown is set (so the
        // list is written) and before they close (Deskbar task de17bc89): the next start reopens them where they were.
        RememberOpenWindows();
        RememberAssistantWindows(leaving: true);
        shutDown = true;
        // The Inbox page open now is kept with the panel's open flag (AppState.TasksPanel.OpenPage, Deskbar task 7328dd4f),
        // read before Dispose and the window's close below tear the page down. Restore opens it again at the next start.
        var page = panel.IsShown ? OpenInboxPageNow : null;
        _ = manager.SaveTasksPanel(PanelState with { Open = panel.IsShown, OpenPage = page });
        Dispose();
        // The task windows close with the app; the list written above is what the next start reopens (RestoreWindows),
        // and their closing here leaves it alone (RememberOpenWindows does nothing once shutDown is set).
        taskWindows.Values.ToList().ForEach(w => w.CloseForGood());
        taskWindows.Clear();
        panel.Shutdown();
        window.CloseForGood();
        ShutdownManagerDock();
        ShutdownAssistantWindows();
    }

    // --- the view ----------------------------------------------------------------------------------------------------

    TasksView View()
    {
        using var pass = drawPass();
        ForgetReopened();
        // A task closed or deleted is not selected any more (ruling 21).
        selection.KeepOnly(tasks.Board);
        // The goal filter narrows the board before anything is grouped or counted (see the header), so the List, the
        // Matrix and the chips' counts all follow it. Ruling G1: no goals, no goal UI and no narrowing.
        var goalBoard = goals?.Board ?? GoalBoard.Empty;
        var showsGoals = goals is not null && goalBoard.Goals.Count > 0;
        if (!showsGoals || goalFilter.Goal.Map(id => goalBoard.Get(id).HasNoValue).GetValueOrDefault(false))
            goalFilter = TaskGoalFilter.All;
        // The search and Claude working come right after it (Task 7, see the header), for the same reason. `searched` is the
        // board before Claude working: the chip's own count is taken on it, so the chip says how many it would show
        // under every other filter, whether it is on or off.
        var whole = WithPendingCloses(tasks.Board);
        // The person filter (Deskbar task 8de0db06) comes in here, so every count taken on `searched` follows it, and the
        // narrowings below, which keep the selected task, can only keep one the person is on. `anyPerson` is the board before
        // it, which the people chips count on: each says what a click on it would list.
        var anyPerson = search.Narrow(goalFilter.Narrow(whole, goalBoard));
        var searched = PersonFilter.Narrow(anyPerson, PersonNow);
        // The task Petre picked stays past the Claude switch (task 10b49554): under "working" a line would otherwise vanish,
        // open thread and all, the moment its session ends its turn, as FoldSubtasks keeps the selected task (b0526e18).
        var claudeBoard = ClaudeWorking.Narrow(searched, claudeFilter, Busy, keep: selection.Current);
        // The "Waiting for merge" chip narrows right after the switch (Deskbar task 4d890f8c), the selected task kept for the
        // same reason. `claudeBoard` is the board before it.
        var mergeBoard = WaitingForMergeOnly.Narrow(claudeBoard, waitingForMerge, MarkWaitsForMerge, keep: selection.Current);
        // The server filter (task 5602b339) last, the selected task kept for the same reason. The Claude switch's parts and
        // the merge chip count before it (they are taken on `searched`); the status chips and the Matrix count the board
        // it narrows, so they say how many of that server's tasks each status holds.
        //
        // THE KEPT TASK MUST HAVE RUN THERE (Deskbar task d077ef48). The selected task is the one Petre last clicked or
        // commented on, often one running on this PC; kept as it was, it stayed in the list under "Only tasks running on
        // IT-PC094", in the Pinned section when it was pinned, and read as running on the server. So under a server filter
        // the selection is kept only if the filter admitted it at some point since it was turned on (hostAdmitted): a task
        // whose session there ends under his eyes stays, as the keep intends, and one that never ran there does not show.
        if (!hostAdmittedFor.Equals(hostFilter))
        {
            hostAdmittedFor = hostFilter;
            hostAdmitted = [];
        }
        hostAdmitted = hostAdmitted.Union(mergeBoard.Tasks.Where(t => hostFilter.HasValue && HostFilter.Admits(hostFilter, t)).Select(t => t.Id));
        var board = HostFilter.Narrow(mergeBoard, hostFilter, keep: selection.Current.Where(hostAdmitted.Contains));
        // The workspace filter as it applies now: "Current workspace" becomes the workspace in front (task ed1a01fc, see
        // TaskWorkspaceFilter.Current), so the groups, the Matrix, every chip's count and where a new task goes all follow a
        // desktop switch, which redraws through ShownStateKey (it holds CurrentWorkspaceId).
        var shown = Resolve(where);
        // Each part of the Claude switch says how many it would show under every other filter (task 10b49554).
        // The parts count under the "Waiting for merge" chip too (task 4d890f8c), as it counts under the switch: every
        // number says what it would show under the other filters in force.
        var mergeSearched = WaitingForMergeOnly.Narrow(searched, waitingForMerge, MarkWaitsForMerge);
        // Under the search's "Closed" tick the closed matches are on the list too, so every such number takes them in (Deskbar
        // task 43592bc5; a closed task can still have a live session).
        int Listed(TaskBoard part) => TaskViews.Count(part, filter, shown, assigneeFilter)
            + (SearchesClosed ? TaskViews.Count(part, TaskFilter.Closed, shown, assigneeFilter) : 0);
        int ClaudeCount(ClaudeSessionFilter part) => Listed(ClaudeWorking.Narrow(mergeSearched, part, Busy));
        // The chip says how many tasks it shows: those the Claude switch admits that wait for a merge, under the status,
        // workspace and assignee filters, so the number is the Claude tab's "Waiting for merge" count under the same filters.
        // Counted without the kept selected task, as the switch's parts are: a line that stays only because it is selected
        // is not one the switch shows (review finding).
        int WaitingForMergeCount() => Listed(
            WaitingForMergeOnly.Narrow(ClaudeWorking.Narrow(searched, claudeFilter, Busy), true, MarkWaitsForMerge));
        // A machine chip's number (task 5602b339): the tasks running there under the switch, the merge chip and the status,
        // workspace and assignee filters, without the kept selected task, as the switch's parts are counted.
        IReadOnlyList<MachineChip> MachineChips()
        {
            var paired = servers();
            if (paired.Count == 0) return [];
            var underOthers = WaitingForMergeOnly.Narrow(ClaudeWorking.Narrow(searched, claudeFilter, Busy), waitingForMerge, MarkWaitsForMerge);
            return new[] { Machine.ThisPc }.Concat(paired.Select(Machine.Of))
                .Select(m => new MachineChip(m, MachineName(m), Listed(HostFilter.Narrow(underOthers, Maybe.From(m))),
                    hostFilter.Map(on => on == m).GetValueOrDefault(false)))
                .ToArray();
        }
        // THE PEOPLE CHIPS (Deskbar task 8de0db06): everyone with a task under the other filters. The number is what All lists
        // after the click, so under the Open status it takes in the tasks waiting on others and the snoozed ones, which All
        // draws in sections of their own (WaitingBelow, SnoozedBelow). A search lists its open matches, and the closed ones
        // under its "Closed" tick (Deskbar task 43592bc5), and another status its own tasks.
        IReadOnlyList<PersonChip> PersonChips()
        {
            if (!InboxShown) return [];
            IReadOnlyList<TaskFilter> listedStatuses = filter == TaskFilter.Open && InboxTabs.TabsApply(filter, search.IsBlank, foundById: false)
                ? [TaskFilter.Open, TaskFilter.WaitingOnOthers, TaskFilter.Snoozed]
                : SearchesClosed ? [filter, TaskFilter.Closed]
                : [filter];
            var underOthers = HostFilter.Narrow(
                WaitingForMergeOnly.Narrow(ClaudeWorking.Narrow(anyPerson, claudeFilter, Busy), waitingForMerge, MarkWaitsForMerge), hostFilter);
            return PersonFilter.Chips(underOthers, PersonNow, whole, board => listedStatuses.Sum(f => TaskViews.Count(board, f, shown, assigneeFilter)));
        }
        // Follow-up to the subtasks spec: a subtask is drawn right under its parent, in the parent's group (TaskViews.UnderParents);
        // such a line is Nested, so it shows the arrow without the parent's name. The Claude working block is split into
        // its working and idle parts by Busy (task 10b49554), once there is a list to tell them by (knowsActivity).
        var split = knowsActivity() ? Busy : (Func<TaskItem, bool>?)null;
        // The Done tasks show the full discs first, then the hollow rings, in the List and in the Matrix alike (task
        // a1debf34, TaskBoard.Pinned): whether a tick is a ring is the running build's fact, so it comes from the service.
        bool Hollow(TaskItem t) => tasks.DeliveryOf(t).Shipping;
        // SEARCH BY ID (task 6e4dc116; TaskSearch has the rule): text that starts a task's id finds that task in whatever
        // section it is in, closed and snoozed included, past every filter, so the lookup is taken on the whole board
        // and grouped by TaskViews.Everywhere, not by the status filter. The chips keep their counts from `board`.
        // The lookup also holds the word matches the filters show (task 0870c5d3: "85" is pull request 85 as well as a
        // word in many titles), so those are the tasks of the ordinary grouping, `filtered`, and only the id and pull
        // request hits come from past the filters.
        // PINNED TASKS NEVER HIDE FROM THE TOP (Deskbar task 5fb35a17, Petre: "pinned tasks should never hide out of the
        // top"). While the Inbox shows its tabs, the one place a pin is drawn, every open pinned task is
        // listed whatever the goal filter, the Claude switch, the merge chip, the
        // assignee or a status chip says: a pin is his "keep this in front of me", and a filter he set for the rest of the
        // list took it away from under him. So the grouping starts from `board` with the pinned tasks put back from
        // `whole` (in the board's own order), and Grouped's keep lets them past the assignee and status
        // filters. The workspace switch is the exception, see below. The chips' counts still come from `board`, so a number says what its filter admits. A search, a search
        // by id, Closed and Snoozed list their matches as before (TabsApply): there the tabs, and so the pin, do not apply.
        // A snooze no longer hides a pinned task (Deskbar task 074a1efc, Petre: "i want the pinned items to not be hidden
        // when they're snoozed"): it keeps its line in the Pinned section with the moon mark, so what he pinned stays in
        // front of him while it sleeps (TaskViews' Admit.Shows lets a kept task past the out-of-view test). That holds for
        // a recurring task asleep between runs too. Not for a task with others (Deskbar task a5dbeef0): see KeptPinned.
        var pinsNeverHide = InboxShown && InboxTabs.TabsApply(filter, search.IsBlank, foundById: false);
        // Except under a machine chip (Deskbar-reports #86, tasks be7c23d5 and d077ef48): "Only tasks running on IT-PC094"
        // is a question about where work runs, and a pinned task running here read as running there. A task awaiting its
        // finished-turn close (AwaitsFinishedClose) stays out: it is on its way out, not put away.
        // A snoozed task with others is not kept (Deskbar task a5dbeef0, InboxTabs.KeepsPinAsleep): it waits on them, so it
        // leaves the top for its workspace's Snoozed section in All (SnoozedBelow takes it, since it is not kept).
        // The workspace switch narrows the pins too (Deskbar task 314d905f, Petre: "when selecting a workspace group, i want it
        // to only show me the tasks that are waiting on others in that workspace group. and maybe the ones that are pinned as
        // well"): under a workspace or a group, With others and Pinned hold that place's tasks only (InboxTabs.KeepsPin).
        // The scope is an argument because Unfiltered, below, counts under another one than the lines on show.
        // A person chip leaves out the pins too (Deskbar task 8de0db06): it asks who a task is with.
        bool KeptPinned(TaskItem t, TaskWorkspaceFilter scope) =>
            PinKept(t, scope) && HostFilter.Admits(hostFilter, t) && PersonFilter.Admits(PersonNow, t);
        // The same with the machine and person chips cleared, for Unfiltered's totals.
        bool PinKept(TaskItem t, TaskWorkspaceFilter scope) => pinsNeverHide && InboxTabs.KeepsPin(t, scope);
        var admittedIds = board.Tasks.Select(t => t.Id).ToHashSet();
        var listedBoard = pinsNeverHide && whole.Tasks.Any(t => KeptPinned(t, shown) && !admittedIds.Contains(t.Id))
            ? new TaskBoard(whole.Tasks.Where(t => admittedIds.Contains(t.Id) || KeptPinned(t, shown)).ToArray())
            : board;
        var byStatus = TaskViews.Grouped(listedBoard, filter, shown, assigneeFilter, split, Hollow, pinsNeverHide ? t => KeptPinned(t, shown) : null);
        // CLOSED TASKS BESIDE THE OPEN ONES (Deskbar task 43592bc5): under the Open and closed filter, and in a search with the
        // "Closed" tick on, whose closed matches go after the status filter's own. Either way only the latest closed ones
        // are drawn (TaskViews.ClosedBesideOpen has why), and ClosedNote says so when some are left out.
        var closedBeside = SearchesClosed || filter == TaskFilter.OpenAndClosed;
        var (filtered, closedCount) = !closedBeside ? (byStatus, 0) : TaskViews.LatestClosed(
            SearchesClosed ? byStatus.Concat(TaskViews.Grouped(listedBoard, TaskFilter.Closed, shown, assigneeFilter)).ToArray() : byStatus);
        var closedNote = closedCount > TaskViews.ClosedBesideOpen ? $"the latest {TaskViews.ClosedBesideOpen} of {closedCount} closed" : "";
        var filteredIds = filtered.SelectMany(g => g.Tasks).Select(t => t.Id).ToHashSet();
        var foundById = search.Found(whole, t => filteredIds.Contains(t.Id));
        var grouped = foundById.Match(found => TaskViews.Everywhere(found, Hollow), () => filtered);
        // A PINNED PARENT TAKES EVERY SUBTASK (task c3cceeb0): only while the Inbox shows with its tabs, the one place a
        // pin is drawn; the List keeps its own nesting. ownKinds is each task's group before the move, so a subtask drawn
        // under its pinned parent still counts in the Inbox tab its own state gives it.
        var pins = InboxShown && InboxTabs.TabsApply(filter, search.IsBlank, foundById.HasValue);
        var ownKinds = grouped.SelectMany(g => g.Tasks.Select(t => (t.Id, g.Kind))).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Kind);
        var (awakeUnderParents, nested) = TaskViews.UnderParents(grouped, pins);
        // ALL SHOWS THE SNOOZED TASKS AT ITS BOTTOM (Deskbar task 6dd66a82, Petre: "let All filter include snoozed as well;
        // at the bottom, in a separate section, called snoozed"). Only while the Inbox shows its tabs (pins) under the Open
        // status: the Snoozed group goes after the others and InboxTabs.Split gives its lines the Snoozed section, which
        // only All holds. Appended AFTER the nesting, on purpose: UnderParents would otherwise move an awake subtask under
        // its snoozed parent, out of its own tab into the Snoozed block, and a snoozed subtask out of Snoozed under its
        // awake parent. The List never gets it (pins needs the Inbox), so its Open view is as before. Same workspace and
        // assignee filters as the open lines, so "Everywhere" or one workspace reads the same for both.
        // A snoozed PINNED task is not among them (Deskbar task 074a1efc): KeptPinned already lists it in the Pinned
        // section on top, so SnoozedBelow leaves it out here, or it would have two lines. One with others is not kept
        // (Deskbar task a5dbeef0), so it is listed here, and only here.
        IEnumerable<TaskGroup> SnoozedBelow(TaskBoard from, TaskWorkspaceFilter scope, TaskAssigneeFilter? who, Func<TaskItem, TaskWorkspaceFilter, bool> kept) =>
            TaskViews.Grouped(from, TaskFilter.Snoozed, scope, who)
                .Select(g => g with { Tasks = g.Tasks.Where(t => !kept(t, scope)).ToArray() })
                .Where(g => g.Tasks.Count > 0);
        // WAITING ON OTHERS, ABOVE SNOOZED (Deskbar task 99d102ec, Deskbar-reports #137, the owner's pick B: "out of view, like
        // a snooze"). A task whose colleague has the next move is out of view (TaskItem.IsOutOfView), so the open groups
        // leave it out; its group goes in right before the Snoozed one, appended after the nesting for the same reasons, and
        // InboxTabs.Split gives its lines the WaitingOnOthers section, which only All holds. Same filters as Snoozed's.
        IEnumerable<TaskGroup> WaitingBelow(TaskBoard from, TaskWorkspaceFilter scope, TaskAssigneeFilter? who) =>
            TaskViews.Grouped(from, TaskFilter.WaitingOnOthers, scope, who);
        var underParents = pins && filter == TaskFilter.Open
            ? awakeUnderParents.Concat(WaitingBelow(listedBoard, shown, assigneeFilter)).Concat(SnoozedBelow(listedBoard, shown, assigneeFilter, KeptPinned)).ToArray()
            : awakeUnderParents;
        // The "Subtasks" checkbox unticked (task 173ef268): the lines drawn under a parent are left out, and the parent's
        // own "· N subtasks" says they are there. Read from the saved state, as OpenFresh reads CurrentWorkspace.
        // A search by id never folds (task 6e4dc116): the subtask asked for by its id would vanish under its parent.
        var showsSubtasks = !PanelState.HideSubtasks || foundById.HasValue;
        // The selected task never folds (task b0526e18, Petre: "i can't interact with the subtask. i should be able to"):
        // a subtask shown from its parent's thread is selected, and folded it had no line to open, act on or scroll to.
        // It folds again once another task is picked.
        // A subtask of a snoozed parent folds as well (task 4c01747c, TaskViews.UnderSnoozedParent), only under a parent
        // these filters admit, so the Snoozed chip leads to it. Not while words are typed in the search box (the parent
        // is off the list then too, so a subtask the words found would vanish), and not in the Snoozed view, which lists
        // snoozed tasks: there a snoozed subtask whose own parent is awake must keep its line. Open and closed lists them too.
        // Nor under a person chip (Deskbar task 8de0db06): the snoozed parent may be with nobody, so it is not listed, and
        // the subtask its chip counted would be nowhere.
        var snoozedFamily = search.IsBlank && filter is not (TaskFilter.Snoozed or TaskFilter.OpenAndClosed) && PersonNow.HasNoValue
            ? TaskViews.UnderSnoozedParent(whole, shown, assigneeFilter)
            : new HashSet<Guid>();
        // A subtask nested under a parent whose thread is open moves into that thread (task 452487b4, TaskViews.IntoOpenThreads):
        // its own line was drawn under the whole thread, out of sight. Its line comes back when the thread closes.
        // THE OPEN PAGE'S TASK STAYS IN THE VIEW (task d5c3b3a9, TaskViews.WithOpenPage has the why): it never folds into
        // its parent, and a filter that no longer lets it through (the search, the Claude switch, a status or workspace
        // filter) has it put back, so the Inbox page Petre is reading is not swapped for the list under him. Only while
        // the Inbox shows a page whose thread the board still has open: back, Close and Delete fold it, and those do leave.
        var openPage = InboxShown && window.InboxPageToKeep is { } paged && expanded.Contains(paged) ? Maybe<Guid>.From(paged) : Maybe<Guid>.None;
        var listed = TaskViews.WithOpenPage(TaskViews.IntoOpenThreads(
            showsSubtasks ? underParents : TaskViews.FoldSubtasks(underParents, nested, selection.Current, snoozedFamily, openPage, pins),
            nested, expanded), whole, openPage, expanded, split, Hollow);
        // A SUBTASK SHOWS ONCE (task 0eb943d8, Petre: "it shows up twice", "clicking the one above takes me to the one
        // below"). A parent's open thread lists its subtasks, so one folded away (Subtasks unticked) or hidden by a filter
        // can still be reached. A subtask that has a line of its own right under the parent is already on screen, and
        // listed in the thread as well it showed twice, one above the other, the entry only jumping to the line. So the
        // thread leaves out every subtask drawn under its parent (TaskViews.DrawnUnderParents). A folded one clicked in
        // the thread opens there, in place (Petre: "let subtasks stay where they are, expand their current place"); one
        // with a line of its own elsewhere goes to that line (WithLinedSubtasks).
        var drawnUnderParents = TaskViews.DrawnUnderParents(listed, nested);
        var listedIds = listed.SelectMany(g => g.Tasks).Select(t => t.Id).ToHashSet();
        // THE SORT (task b6afd4f1, TaskSorts): the List's lines ordered inside each group by age or cost, a subtask moving
        // with its parent. Only the List's groups: the Inbox takes `listed` as it was and sorts its own captions by the
        // time its lines show (WithInbox), and the Matrix is not sorted (its cells are small, and it has no Cost column).
        // Only the FULL List is sorted (review of this change): the Cost and Age headers are the sort's only sign and
        // control on the List, and the slim line has no header, so a slim List sorted from the Inbox's menu or the pipe
        // would show its lines reordered and refuse every drag with nothing on screen saying why. The sort stays saved,
        // and the List sorts again as soon as it is wide enough to show the header. The width is the one the view's Slim is set
        // from further down (its `width`).
        var groups = TaskSorts.Sorted(listed, nested, TasksPanelLayout.Slim(dockedWidth.GetValueOrDefault(PanelState.Width)) ? TaskSort.Own : PanelState.Sort)
            .Select(g => new TaskGroupView(g.Kind,
                TaskViews.GroupName(g.Kind) + (g.Kind == TaskGroupKind.Closed && closedNote.Length > 0 ? $", {closedNote}" : ""), g.Tasks.Select(Row).Select(row => WithLinedSubtasks(row with
            {
                Nested = nested.Contains(row.Id),
                Subtasks = row.Subtasks.Where(sub => !drawnUnderParents.Contains(sub.Id)).ToArray(),
            }, listedIds)).ToArray()))
            .ToArray();
        var filters = FilterOrder.Select(f => (Filter: f, Count: TaskViews.Count(board, f, shown, assigneeFilter)))
            // The Snoozed chip (task 6da8d7eb) shows only while something is snoozed, or while it is the filter in force (so
            // the last snooze running out does not pull the chip from under the view it is showing).
            .Where(x => x.Filter is not (TaskFilter.Snoozed or TaskFilter.WaitingOnOthers) || x.Count > 0 || filter == x.Filter)
            .Select(x => new TaskFilterChip(x.Filter, $"{FilterName(x.Filter)} {x.Count}", x.Filter == filter,
                x.Filter == TaskFilter.WaitingOnYou && x.Count > 0))
            .ToArray();
        // Every workspace menu of the window (move, the workspace filter, the new-task window's chip) is the task list's one
        // workspace menu: chips in their colours, in the bar's order, grouped as on the bar, none first, under the Recent
        // row of the workspaces the newest tasks went to (task 46eddcb0), which is why it is handed the whole board.
        var places = WorkspaceChipMenu.Entries(manager.State, withNone: true, tasks: tasks.Board.Tasks);
        var addTarget = AddTargetOf(shown);
        // The Matrix's four cells (Ruling 28), drawn instead of the groups while the switch says so (AppState.TasksMatrix).
        // Not split by Busy (task 10b49554 review): a compact Matrix line shows no sessions, so a line moving between
        // working and idle would jump inside its cell with nothing on screen to say why.
        var matrix = TaskViews.Matrix(board, filter, shown, assigneeFilter, Hollow);
        var cellTasks = showsSubtasks ? matrix : TaskViews.FoldSubtasks(matrix, selection.Current, snoozedFamily);
        var cellIds = cellTasks.SelectMany(c => c.Tasks).Select(t => t.Id).ToHashSet();
        var cells = cellTasks
            .Select(c => new TaskCellView(c.Quadrant, TaskViews.GroupName(TaskViews.KindOf(c.Quadrant)),
                c.Tasks.Select(Row).Select(row => WithLinedSubtasks(row, cellIds)).ToArray()))
            .ToArray();
        // THE LINES HOLD STILL while Petre is at an open thread (task 106bc422, TasksBoard.LineHold.cs): the last drawn
        // arrangement, each line with its content as it is now, until he folds the thread, leaves the panel alone or asks
        // for another list.
        var (heldGroups, heldCells) = Held(groups, cells, HoldShape(shown, foundById.HasValue), whole);
        var (menuGoals, filterGoals) = showsGoals ? GoalChoices(goalBoard) : NoGoalChoices;
        // THE PANEL'S WIDTH DECIDES TWO THINGS (Task 8; spec "Lines at panel width", "The Matrix"): slim lines below 850
        // DIP, and the List / Matrix switch only from 780. It is the width the panel DOCKED at (TasksPanel.DockedWidth,
        // fix round 1), which is the saved width clamped to half the screen it docks on: after a move to a smaller
        // screen or a scale change the panel is narrower than the saved width, and the lines must follow what is drawn
        // (review Important 1: a saved 800 on a 640 DIP panel offered the Matrix). Before the first dock (OpenFresh draws
        // before the panel docks) it is the saved width; the first dock's pulse then redraws if the clamp moved it.
        var width = dockedWidth.GetValueOrDefault(PanelState.Width);
        var matrixAllowed = TasksPanelLayout.MatrixAllowed(width);
        // The view carries the CHOICE (where), not the resolved filter, so the toolbar can tick its "Current workspace" checkbox.
        return WithInbox(new TasksView(filters, WorkspaceFilterLabel(shown), where, places, heldGroups, EmptyText(), addTarget)
        {
            // The Inbox's scope buttons are named after where Petre is (task 6f96cb6e, "rename This workspace to the name
            // of the workspace. same for the group"): the workspace in front, and its group while it has one.
            HereName = PlaceOf(manager.TaskWorkspaceId) is { Workspace.HasValue: true } here ? here.Name : "No workspace",
            HereGroup = CurrentGroup().Map(g => g.Name),
            // The manager's open question (task 61e4d143, ManagerQuestion), whatever the filters: it is not a task, and it
            // has priority. Only while there is a manager to open; the Stats view leaves it out (TasksWindow draws it).
            // A permission question of the manager's outranks it (task 1e8c8b98, App.ManagerAskOf).
            // Since step 2 of the project assistant design an assistant's question and answer show on its project's line
            // (InboxProjectSummary.AssistantSays), so the panel's manager line is not drawn.
            ManagerAsks = null,
            // The setting is Petre's and the width never changes it: a panel too narrow for the Matrix shows the List and
            // leaves AppState.TasksMatrix as it is, so widening it again brings the Matrix back.
            // A search by id shows the List even under the Matrix setting: the Matrix has no Closed or Snoozed cell, and
            // the task asked for could be either (task 6e4dc116). Nor while closed tasks are listed beside the open ones
            // (Deskbar task 43592bc5), for the same reason.
            Matrix = manager.State.TasksMatrix && matrixAllowed && foundById.HasNoValue && !closedBeside && !InboxShown,
            MatrixAllowed = matrixAllowed,
            Slim = TasksPanelLayout.Slim(width),
            Cells = heldCells,
            ShowsGoals = showsGoals,
            Goals = menuGoals,
            GoalFilterChoices = filterGoals,
            GoalFilter = goalFilter,
            GoalFilterLabel = showsGoals ? GoalFilterLabel(goalBoard) : "",
            AssigneeFilter = assigneeFilter,
            AssigneeFilterLabel = AssigneeFilterLabel(),
            Search = search.Text,
            SearchesText = PanelState.SearchInText,
            SearchesClosed = PanelState.SearchInClosed,
            ClosedNote = closedNote,
            ClaudeFilter = claudeFilter,
            ClaudeCount = ClaudeCount(ClaudeSessionFilter.Any),
            ClaudeWorkingCount = ClaudeCount(ClaudeSessionFilter.Working),
            ClaudeIdleCount = ClaudeCount(ClaudeSessionFilter.Idle),
            WaitingForMerge = waitingForMerge,
            WaitingForMergeCount = WaitingForMergeCount(),
            // The machine chips of the workspace row (task 5602b339): this PC and every paired server, each with how many
            // tasks run there under every other filter in force; none while no server is paired, so the row is as before.
            Machines = MachineChips(),
            // The people chips under it (Deskbar task 8de0db06); none while no task is with anyone.
            People = PersonChips(),
            ShowsSubtasks = showsSubtasks,
            // The Stats view counts the whole board, not the filtered one: it is about the work, not about what a filter
            // shows (spec 2026-11-25-task-stats-design.md, "What it shows"). Made only while it shows.
            Stats = statsShown ? TaskStats.Of(tasks.Board, now(), TimeZoneInfo.Local, TaskStats.DaysToShow(tasks.Board, now(), TimeZoneInfo.Local)) : null,
            Columns = PanelState.ColumnWidths,
            Sort = PanelState.Sort,
            // What this PC runs for another PC (TasksBoard.Hosted.cs, task ee0bf0c4); null where it hosts nothing.
            Hosted = HostedSessions?.Invoke() is { Lines.Count: > 0 } hosted ? hosted : null,
        }, listed, nested, foundById.HasValue, ownKinds, underParents, Unfiltered);

        // THE LIST WITH EVERY HIDING FILTER CLEARED (task e11a8854), for the Inbox cards' "of N": what each tab would count
        // once every chip under the header is cleared. The same steps as `listed` above, with the status back to Open, no
        // Claude switch, no assignee, no goal, and the workspace back to the header's own switch (a workspace picked by name
        // goes to Everywhere, as its chip's × does). The search is not cleared: WithInbox asks for this only while the
        // search box is empty. Folded subtasks stay folded, since folding hides no task.
        (IReadOnlyList<TaskGroup> Listed, IReadOnlySet<Guid> Nested, IReadOnlyDictionary<Guid, TaskGroupKind> OwnKinds) Unfiltered()
        {
            var everyShown = where.Any || where.Follows ? shown : TaskWorkspaceFilter.All;
            // The pinned tasks kept here as in `filtered` (Deskbar task 5fb35a17), under this count's own
            // workspace scope, so a tab never reads more lines than its N.
            var all = TaskViews.Grouped(whole, TaskFilter.Open, everyShown, TaskAssigneeFilter.All, split, Hollow, pinsNeverHide ? t => PinKept(t, everyShown) : null);
            var kinds = all.SelectMany(g => g.Tasks.Select(t => (t.Id, g.Kind))).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Kind);
            var (awake, moved) = TaskViews.UnderParents(all, pins);
            // All's snoozed lines (Deskbar task 6dd66a82) count in its "of N" too, added after the nesting as in `listed`.
            // The waiting-on-others lines (Deskbar-reports #137) count in its "of N" too, above the snoozed ones as in `listed`.
            var under = pins ? awake.Concat(WaitingBelow(whole, everyShown, null)).Concat(SnoozedBelow(whole, everyShown, null, PinKept)).ToArray() : awake;
            // Nothing folds under a snoozed parent while a person is picked, as in `listed` (snoozedFamily), or the total
            // would leave out lines the list shows.
            var family = PersonNow.HasValue ? new HashSet<Guid>() : TaskViews.UnderSnoozedParent(whole, everyShown, TaskAssigneeFilter.All);
            var lines = TaskViews.WithOpenPage(TaskViews.IntoOpenThreads(
                showsSubtasks ? under : TaskViews.FoldSubtasks(under, moved, selection.Current, family, openPage, pins),
                moved, expanded), whole, openPage, expanded, split, Hollow);
            return (lines, moved, kinds);
        }
    }

    // A person's name by login, for a sentence: the first one a task knows, else the login.
    string PersonName(string login) =>
        tasks.Board.Tasks.SelectMany(t => t.People).Where(p => string.Equals(p.Login, login, StringComparison.OrdinalIgnoreCase))
            .TryFirst(p => p.Name.HasValue).Map(p => p.Shown).GetValueOrDefault(login);

    // What an empty list says: under a search or the Claude switch, that THEY found nothing, since "Nothing open" would be
    // wrong while open tasks are only hidden by them; otherwise the status filter's own line.
    string EmptyText() =>
        !search.IsBlank ? "No task matches the search."
        // The chip (task 4d890f8c) before the switch: it is the narrower of the two and the one just ticked.
        : PersonNow.HasValue ? $"No task here is with {PersonName(PersonNow.Value)}."
        : hostFilter.HasValue ? $"Nothing runs on {MachineName(hostFilter.Value)}."
        : waitingForMerge ? "No task waits for a merge."
        : claudeFilter switch
        {
            ClaudeSessionFilter.Any => "Claude has no session open on any of these.",
            ClaudeSessionFilter.Working => "Claude is not working on any of these.",
            ClaudeSessionFilter.Idle => "No idle Claude session on any of these.",
            _ => EmptyText(filter),
        };

    // STALE AT MIDNIGHT (review M7, known): "this week" and "this month" are read when a view is made, and nothing makes
    // a view when the day changes, so a window left open over midnight into a new week offers last week's goals until
    // the next redraw (any task or goal change, a filter click, reopening the window). Pull request 2 redraws on a day
    // change, with the planner's review.
    //
    // The goals the window offers, both from ONE read of today (review M2): the "Goal" menu's (this month's then this
    // week's OPEN goals, the ones a task can be linked to) and the goal filter's (those two periods' goals of every
    // status, since a done goal's tasks are still worth finding, plus the goal in force when it is of another period, so
    // the filter in force is always on its own menu).
    (IReadOnlyList<GoalChoice> Menu, IReadOnlyList<GoalChoice> Filter) GoalChoices(GoalBoard board)
    {
        var today = goals!.Today;
        var current = board.In(GoalPeriod.MonthOf(today)).Concat(board.In(GoalPeriod.WeekOf(today))).ToArray();
        var inForce = goalFilter.Goal.Bind(board.Get).Where(g => current.All(c => c.Id != g.Id));
        return (current.Where(g => g.IsOpen).Select(ChoiceOf).ToArray(),
            current.Concat(inForce.HasValue ? [inForce.Value] : Array.Empty<Goal>()).Select(ChoiceOf).ToArray());
    }

    static readonly (IReadOnlyList<GoalChoice> Menu, IReadOnlyList<GoalChoice> Filter) NoGoalChoices = ([], []);

    static GoalChoice ChoiceOf(Goal goal) => new(goal.Id, goal.Title, goal.Kind == GoalKind.Month ? "month" : "week");

    string GoalFilterLabel(GoalBoard board) =>
        goalFilter.Any ? "Goal: all"
        : goalFilter.Goal.Bind(board.Get).Map(g => $"Goal: {g.Title}").GetValueOrDefault("Goal: none");

    // A task closed here shows under the status it had while its undo window lasts, so its line keeps its place.
    // Closing moves neither Raised nor anything else the groups sort by, so the line is drawn exactly where it was.
    TaskBoard WithPendingCloses(TaskBoard board) =>
        pendingCloses.Count == 0
            ? board
            : new TaskBoard(board.Tasks.Select(t => t.Status == TaskStatus.Closed && pendingCloses.TryGetValue(t.Id, out var p)
                ? t with { Status = p.Was }
                : t).ToArray());

    // A line closed here whose task is open again (reopened from the pipe, or from the bar) is not pending any more. The
    // thread its close folded opens again, as Undo opens it (task 44605767).
    void ForgetReopened() =>
        pendingCloses.Where(p => tasks.Board.Tasks.All(t => t.Id != p.Key || t.Status != TaskStatus.Closed)).ToList()
            .ForEach(p =>
            {
                p.Value.Timer.Dispose();
                pendingCloses.Remove(p.Key);
                if (p.Value.Expanded) expanded.Add(p.Key);
            });

    // THE LINE HE TICKED STAYS WHILE HE IS AT THE PANEL (task af38579b, Petre: "when i mark the task as done, don't hide it
    // if i'm on that screen, going through tasks, so they don't jump up and down, which could result in me pressing the
    // wrong thing"). Going down the list closing one task after another, the line he closed six seconds ago left and every
    // line under it moved up a place, so the line under his pointer, the one he was about to tick, became the next task.
    // So the six seconds end the line only when the panel is idle (LineHold.cs: untouched for IdleAfter, or never touched,
    // as with a close from the pipe). While he is still at the panel the line stays where it was, struck through with Undo
    // (Undo still works: nothing he can see has changed), and it leaves when the panel goes idle (OnIdleTick) or is hidden
    // (Hide). Every line closed in that stretch leaves in the same redraw, so the list moves once, while he is not at it.
    // Since task 0469ea9b the pointer leaving the panel ends it too (PointerLeft): a line whose six seconds run out while
    // the pointer is away leaves at once, as on an idle panel.
    void UndoWindowOver(Guid id)
    {
        if (!pendingCloses.TryGetValue(id, out var pending)) return;
        if (idle || pointerAway)
        {
            Forget(id);
            return;
        }
        // Touched lately means the idle timer is running (Touch arms it), so its last tick lets this line go.
        pending.Timer.Dispose();
        pendingCloses[id] = pending with { Over = true };
    }

    // The panel went idle or was hidden, or the pointer left it (PointerLeft): every line whose six seconds ran out while
    // he was at the panel leaves. Only takes them off the pending list; the caller redraws: the whole board (OnIdleTick,
    // PointerLeft), or the task windows only (Hide, whose panel is going off screen).
    void LetOverClosesGo() =>
        pendingCloses.Where(p => p.Value.Over).Select(p => p.Key).ToList().ForEach(id =>
        {
            pendingCloses.Remove(id);
            // Out of a held list too, as Forget does (task 106bc422).
            letGo.Add(id);
        });

    // The undo window is over: the line leaves.
    void Forget(Guid id)
    {
        if (!pendingCloses.Remove(id, out var pending)) return;
        pending.Timer.Dispose();
        // His own close: its line leaves at the end of the undo window even while the list holds still (task 106bc422).
        letGo.Add(id);
        Refresh();
    }

    // Internal so a test reads what a line is built from (the answer options a later drawing makes buttons of).
    internal TaskRowView Row(TaskItem task) => RowOf(task, expanded.Contains(task.Id));

    // A line as drawn, its thread (comments, sessions, subtasks) filled in only when `open`: a line whose thread is
    // expanded in the panel, or always for a task window (OpenWindow), which shows the whole task.
    // A row's subtask entries as one view draws them, given every task that has a line of its own in that view (review of
    // task 0eb943d8). A subtask with a line (a waiting one in the pinned block, a closed one under Closed, any in the
    // Matrix's cells) opens its thread on that line, so its entry carries no thread in place, which would draw the same
    // thread twice and leave its comment box half-wired, and the entry goes to the line instead (HasLine).
    static TaskRowView WithLinedSubtasks(TaskRowView row, IReadOnlySet<Guid> lined) =>
        row.Subtasks.Any(sub => lined.Contains(sub.Id))
            ? row with { Subtasks = row.Subtasks.Select(sub => lined.Contains(sub.Id) ? sub with { Row = null, HasLine = true } : sub).ToArray() }
            : row;

    // `inPlace`: whether a subtask whose thread is open carries its own row for the parent's thread to draw it in place.
    // Only the parent's own row does: the subtask's row is built with it off, so a hand-edited file where a task is its
    // own parent, or two tasks are each other's, cannot recurse for ever (review of task 0eb943d8).
    TaskRowView RowOf(TaskItem task, bool open, bool inPlace = true) => RowOf(task, open, inPlace, LiveQuestionComment(task));

    // `liveQuestion`: the comment holding the question the task waits on now (LiveQuestionComment), worked out once per row.
    TaskRowView RowOf(TaskItem task, bool open, bool inPlace, Maybe<Guid> liveQuestion) => new(
        task.Id,
        task.Title,
        LineDetail(task, withQuestion: true),
        task.Status,
        task.IsClaudes,
        SessionsText(task),
        task.Sessions.Count,
        task.Sessions.Count(s => s.IsLive),
        // A task a sort-out session is filing says "sorting out" on its workspace chip in place of "none" (sort-out session
        // design, step 2), as the bar's line does: while that session runs the task is a Claude task, usually not a line on
        // the bar, so the panel is where Petre sees it.
        task.SortingOut && task.WorkspaceId.HasNoValue
            ? new TaskPlaceChoice(Maybe<Guid>.None, FloatingBar.SortingOutText, null, SortOut: true)
            : PlaceOf(task.WorkspaceId),
        task.Comments.Count,
        open,
        pendingCloses.ContainsKey(task.Id),
        open ? ThreadOf(task, liveQuestion) : [])
    {
        // The latest status change with who and why, the status chip's tooltip (Deskbar task 7cbffc3d); null for none.
        StatusTip = TaskStatusLog.Tip(task, TipWhen).GetValueOrDefault(),
        // The line's detail while its open thread shows the question (task 968c2216): the same detail with the question
        // left out, since the chat under it carries it. TasksWindow picks it only when that comment is on show.
        DetailInThread = liveQuestion.HasValue ? LineDetail(task, withQuestion: false) : null,
        Created = task.Created,
        Assignee = task.Assignee,
        Description = task.Description,
        Brief = task.Brief.GetValueOrDefault(),
        // The words he typed before a session renamed the task (task e487e2e6): the page's first bubble.
        FirstWords = task.FirstWords,
        // The answers the open question offers (TaskItem.QuestionOptions), for the buttons under it; empty for none.
        QuestionOptions = task.QuestionOptions,
        // Whether it waits on a deploy hand-over rather than a question (task a87891ca): the mark, the header and the chip.
        AwaitsDeploy = task.AwaitsDeploy,
        // Whether its question only asks for a merge (task b99e5596): the page's mark when the task has no Inbox line.
        AsksMerge = AskedPullRequests.AsksMerge(task),
        // Whether one of its own pull requests is open by GitHub's last answer (InboxTabs.HasOpenPullRequest): the page's
        // "Waits for merge" when the task has no Inbox line and nothing else is asked of it.
        WaitsForMerge = WaitsForMerge(task),
        // A comment of his its session took but started no turn with (task 9174d637): the header says so, not "idle".
        NotPickedUp = tasks.NotPickedUpWords(task.Id).GetValueOrDefault(),
        // Deskbar follows the runs on its merge (task 6467ebcd): the header names the run its session waits for, not "idle".
        WaitsForRuns = tasks.RunWait(task.Id).GetValueOrDefault(),
        Important = task.Important,
        Urgent = task.Urgent,
        SnoozedUntil = task.SnoozedUntil.Map(until => (DateTimeOffset?)until).GetValueOrDefault(),
        PinnedOnTop = task.PinnedOnTop,
        WithOthers = task.WithOthers,
        People = task.People,
        Priority = task.Priority,
        Evergreen = task.Evergreen,
        CloseWhenFinished = task.CloseWhenFinished,
        // The repeat (task 0b78269e): the schedule's text (the menu's tick) and words (the line's mark, Task 9), and when
        // the next run is due.
        RepeatText = task.Repeat.Map(r => r.Schedule.Text).GetValueOrDefault(),
        RepeatLabel = task.Repeat.Map(r => r.Schedule.Label).GetValueOrDefault(),
        NextRun = task.NextRun.Map(next => (DateTimeOffset?)next).GetValueOrDefault(),
        RepeatModel = task.Repeat.Map(r => r.Model).GetValueOrDefault(),
        PullRequests = task.PullRequests,
        PullRequestStates = task.PullRequests.Select(pr => (pr.Key, State: tasks.StateOf(pr))).Where(x => x.State.HasValue)
            .ToDictionary(x => x.Key, x => x.State.Value),
        Issues = task.Issues,
        Cost = task.Cost.GetValueOrDefault(),
        DeployPullRequests = task.DeployPullRequests,
        DeployBuilt = DeployWait.Built(task).Map(built => (bool?)built).GetValueOrDefault(),
        // The red main it fixes and how many tasks wait (task ac76f81c): the Inbox line's lead words under Fixes red main.
        RedMainFix = FixesRedMain(task) && RedFixes().TryGetValue(task.Id, out var redFix) ? RedMainFixes.WordsOf(redFix) : null,
        // Its pull request red while main is red, and the task fixing main (Deskbar-reports #169, RedMainWaits): the line's
        // lead words and the page's band, so a red pull request that only waits on main's fix does not read as ignored CI.
        RedWithMain = RedMainWaits.Of(task, tasks.Watch, tasks.Board)
            .Map(wait => (RedWithMainView?)new RedWithMainView(RedMainWaits.WordsOf(wait), wait.Fixer.Id, wait.Fixer.Title,
                RedMainWaits.FixPull(wait).Map(fix => fix.Label).GetValueOrDefault(), wait.WaitsOnMerge, wait.Merged))
            .GetValueOrDefault(),
        // Whether a Done task's change runs in this Deskbar yet: the ring and the outlined chip until it does (task 8470d176).
        Delivery = tasks.DeliveryOf(task),
        // Whether its menu offers "Mark deployed": merged, and a pull request outside this build's repository not
        // reported yet (task 8470d176, phase 2; TaskService.CanMarkDeployed).
        CanMarkDeployed = tasks.CanMarkDeployed(task),
        // The last action's refusal when it was on this task (task 41f08dba, see lineProblem): drawn under the title.
        Problem = lineProblem is { } refused && refused.Task == task.Id ? refused.Text : null,
        // Null for no goal and for a link to a goal that no longer exists, which reads as no goal everywhere.
        Goal = goals?.GoalOf(task).Map(ChoiceOf).GetValueOrDefault(),
        // Only an open thread shows them, and an ended one's state looks on disk for its transcript (see the header).
        SessionList = open ? sessionsOf(task) : [],
        // Of its live sessions, how many Claude is busy in now (Task 8): their squares wear a halo.
        WorkingCount = workingOf(task),
        // The paired server its newest live hosted session runs on, and that server's machine name, for the line's chip
        // (Deskbar task 5602b339). None for a task whose live sessions all run on this PC.
        Host = HostFilter.HostOf(task),
        HostMachine = HostFilter.HostOf(task).Map(MachineName).GetValueOrDefault(),
        // This PC's name for the page header (Deskbar task c853011f), only while a server is paired, so "where does it run"
        // has two answers, and only for a task whose live sessions all run here (a hosted one has HostMachine).
        LocalMachine = HostFilter.HostOf(task).HasNoValue && task.Sessions.Any(s => s.IsLive && !s.Hosted) && servers().Count > 0
            ? Environment.MachineName : null,
        // Deskbar is taking a message to one of its sessions (task 573d3323): the page's mark shows Claude working.
        TakingMessage = takingMessage(task),
        // Its sessions work by their subagents alone (Deskbar task a4094a85): the page says "Claude's agents are working".
        ThroughAgents = throughAgents(task),
        // An idle session waiting on a command or a Monitor of its own (Deskbar task a4094a85): the page names the wait.
        WaitsInBackground = task.Status != TaskStatus.Closed ? waitsInBackground(task) : null,
        // What Deskbar is doing to a session that cannot run yet (Deskbar task 05ff383d): the page's working line says it.
        // Only an open task's page shows it, and it reads dictionaries in memory, so every line can ask.
        // A hosted session at work (Deskbar task ec5f971a, ClaudeWakeStep.Server) is named by its server: "on IT-PC094".
        WakeStep = task.Status != TaskStatus.Closed
            ? wakeStepOf(task).Map(step => step.Server.HasValue ? step with { Words = "on " + MachineName(step.Server.Value) } : step).GetValueOrDefault()
            : null,
        // A start of the task in flight (task ef2b68c9): its Start Claude on this stays out until the session is found.
        // Reads a dictionary in memory, so every line can ask.
        Starting = task.Status != TaskStatus.Closed && starting(task),
        // The line menu's "Sort it out" or "Sort it out again" (SortOutSession.MenuText), null where it is not offered.
        SortOutMenuText = SortOutSession.MenuText(task).GetValueOrDefault(),
        // Whether Open Claude can open anything (task 6a57f59b): asked of every Claude task's line, not only an open one,
        // since the line's Claude icon and its menu need it. Its cost is one session's folder and transcript on disk.
        // A closed task has neither Claude button, so it is not asked (its folder and transcript would be looked up for nothing).
        OpensSession = task.IsClaudes && task.Status != TaskStatus.Closed && opensSession(task),
        // Whether the Stop button shows (task e58a63c4): a working background session. Not asked of a closed task, nor of
        // one with nothing working, so the common line costs one count.
        StopsClaude = task.Status != TaskStatus.Closed && workingOf(task) > 0 && stopsClaude(task),
        // Start anyway and Hold on the line's menu (task baf83d68): both read Deskbar's own status line and lists in
        // memory, no disk, so every open line can ask.
        StartsAnyway = task.Status != TaskStatus.Closed && startsAnyway(task),
        Holds = task.Status != TaskStatus.Closed && holds(task),
        HoldsUntilLimits = task.Status != TaskStatus.Closed && holdsUntilLimits(task),
        // "End all sessions (N)" on both "⋯" menus (Deskbar-reports #32): the task's sessions and the latest list in
        // memory, no disk, so every line can ask. A closed task's sessions can still run (a refused close, a lost
        // process), so it is asked of every task that has sessions at all.
        EndableSessions = task.Sessions.Count == 0 ? 0 : endable(task),
        // Subtasks (Petre's pick A): the parent's title in front of a subtask's, and a parent's open subtasks' count.
        ParentTitle = tasks.Board.ParentOf(task).Map(p => (string?)FloatingBar.FirstLine(p.Title)).GetValueOrDefault(),
        // ...and the parent's id, for the subtask's way back to it (task 54b39c4c: "Subtask of" in the thread, "Open
        // parent" in the line's menu, the task window's Parent section).
        ParentId = tasks.Board.ParentOf(task).Map(p => (Guid?)p.Id).GetValueOrDefault(),
        SubtaskCount = tasks.Board.OpenSubtaskCount(task.Id),
        // ...and how many of them hold its close back (task a718f630): Done ones close with it, so they do not.
        CloseHeldBy = tasks.Board.CloseHeldByCount(task.Id),
        // Claude still at it (task 37cd7081): the tick's tip says it will offer to stop Claude.
        ClaudeWorking = TaskBoard.ClaudeStillWorking(task),
        // Not finished and not merged (task 579f2e4c): the tick's tip says it will ask before closing.
        Unfinished = tasks.Unfinished(task),
        // EVERY SUBTASK, FOR THE PAGE'S HEADER (task f44b6ce4; before it, task 2106492b's open ones only): a task's page
        // lists them all at its top, open ones first in board order, then closed ones latest first (TaskBoard.ChildrenOf,
        // through Family). Nothing is taken out for having a line elsewhere, unlike Subtasks below: the page hides the
        // list. On a page, and on the line of an open parent (below), so a line with no subtasks costs one scan.
        // Each carries the mark its own Inbox line would wear (task 35bdee23, InboxMarkOf), for the shelf's tiles.
        // AND FOR THE PARENT'S INBOX LINE (task acd0897e; Petre, on a finished parent under Finished whose open subtasks
        // were in other blocks: "parents should show me all children, in different statuses. i can't close this and
        // there's no reason why"). The line lists them too (TasksWindow.SubtaskShelfOnLine), so while the Inbox is on show
        // every row of an open task that has subtasks carries them, not only an open thread's. Not for the List or the
        // Matrix, which draw no such list: Family sorts the whole pile and works out each subtask's mark, so it is paid
        // only where it is drawn. The cheap Any comes before it, since most lines have no subtasks at all.
        PageSubtasks = open || (InboxShown && task.Status != TaskStatus.Closed && tasks.Board.Tasks.Any(t => t.ParentId == task.Id))
            ? tasks.Board.Family(task.Id).Map(f => f.Subtasks.Select(c => new SubtaskView(c.Id, FloatingBar.FirstLine(c.Title), c.Status, c.StatusLine)
                    {
                        Mark = InboxMarkOf(c),
                    }).ToArray())
                .GetValueOrDefault([])
            : [],
        // An open thread lists the task's subtasks (follow-up: an open parent showed none of them).
        Subtasks = open
            // EVERY SUBTASK CARRIES ITS WHOLE ROW (task 249a1e8a; Petre, on a screenshot of a parent's thread where the
            // subtask was a bare "↳ title · status" entry: "subtasks should get all buttons like the parents do; they are
            // regular tasks, upgrade them"). The parent's thread draws it as a full line from this row, with the toggles,
            // the comments, Open Claude and the menu's buttons a line has, and its thread, filled in while it is open, in
            // place under that line (task 0eb943d8, Petre: "let subtasks stay where they are, expand their current
            // place"). Nested, so the line shows "↳" without the parent's name: the parent is the thread around it.
            // Subtasks are one level deep and the subtask's row is built with inPlace off, so this never nests further.
            ? tasks.Board.Family(task.Id).Map(f => f.Subtasks.Select(c => new SubtaskView(c.Id, FloatingBar.FirstLine(c.Title), c.Status, c.StatusLine)
                    {
                        Row = inPlace && c.Id != task.Id ? RowOf(c, open: expanded.Contains(c.Id), inPlace: false) with { Nested = true } : null,
                        // Its tick in the thread (task 0eb943d8, "how do i close subtasks?"): Undo while its close can be
                        // undone, and the tip a line's tick would have.
                        Closing = pendingCloses.ContainsKey(c.Id),
                        // For a drag of its entry out of the thread (task f64d06ae): the drop rule asks for it.
                        Quadrant = c.Quadrant,
                        // An evergreen subtask's tick is held, with the evergreen tip (Deskbar task 8e5b3ab2): Close is in
                        // its menu only. The tip is in the thread's signature, so a change of the mark redraws the tick.
                        TickTip = c.Evergreen ? TaskViews.EvergreenTickTip
                            : TaskViews.TickTip(c.IsClaudes, tasks.Board.CloseHeldByCount(c.Id), TaskBoard.ClaudeStillWorking(c), tasks.Unfinished(c),
                                carriesDone: tasks.Board.OpenSubtaskCount(c.Id) > 0),
                        Evergreen = c.Evergreen,
                    }).ToArray())
                .GetValueOrDefault([])
            : [],
        // TASK LINKS (docs/superpowers/specs/2026-11-25-task-links-design.md): the original a closed duplicate names, for
        // its status words, and while the thread is open the links it lists: what it duplicates, its duplicates and its
        // related tasks.
        DuplicateOfTitle = tasks.Board.DuplicateTarget(task).Map(o => (string?)FloatingBar.FirstLine(o.Title)).GetValueOrDefault(),
        DuplicateOfId = tasks.Board.DuplicateTarget(task).Map(o => (Guid?)o.Id).GetValueOrDefault(),
        // FIXED BY (Deskbar task 29187cc1): the task whose work fixed this one, and the tasks this one's work fixes, for
        // the bands at the top of the task's page. On every row, as DuplicateOfId is, since a task window's row is not an
        // expanded one and its page draws the bands too.
        FixedBy = tasks.Board.FixedByTarget(task).Map(o => (TaskLinkView?)LinkView(o, TaskLinkKind.FixedBy)).GetValueOrDefault(),
        Fixes = tasks.Board.FixesOf(task.Id).Select(f => LinkView(f, TaskLinkKind.Fixes)).ToArray(),
        Links = expanded.Contains(task.Id) ? LinksOf(task) : [],
    };

    // A task's links as its open thread lists them: the task it duplicates first, then its duplicates, then related tasks.
    IReadOnlyList<TaskLinkView> LinksOf(TaskItem task) =>
        tasks.Board.Links(task.Id).Match(links =>
            links.DuplicateOf.ToList().Select(o => LinkView(o, TaskLinkKind.DuplicateOf))
                .Concat(links.Duplicates.Select(d => LinkView(d, TaskLinkKind.Duplicate)))
                .Concat(links.FixedBy.ToList().Select(f => LinkView(f, TaskLinkKind.FixedBy)))
                .Concat(links.Fixes.Select(f => LinkView(f, TaskLinkKind.Fixes)))
                .Concat(links.Related.Select(r => LinkView(r, TaskLinkKind.Related)))
                .ToArray(),
            () => Array.Empty<TaskLinkView>());

    static TaskLinkView LinkView(TaskItem task, TaskLinkKind kind) =>
        new(task.Id, FloatingBar.FirstLine(task.Title), task.IsDuplicate ? TaskViews.DuplicateName : TaskViews.StatusName(task.Status),
            !task.IsOpen || task.Status == TaskStatus.Done, kind);

    // The mockup's sessions column: how many, and whether any is still live. Empty for a note.
    internal static string SessionsText(TaskItem task)
    {
        var (count, live) = (task.Sessions.Count, task.Sessions.Count(s => s.IsLive));
        var noun = count == 1 ? "1 session" : $"{count} sessions";
        return count == 0 ? ""
            : live == count ? noun
            : live == 0 ? $"{noun}, ended"
            : $"{noun}, {live} live";
    }

    // A line's detail (TaskRowView.Detail), with or without the question (task 968c2216, DetailInThread).
    // A snoozed line (only the Snoozed filter shows one) says when it comes back, ahead of its usual detail.
    // A closed duplicate (task links) says what it duplicates ahead of its usual detail, so the closed view tells it
    // apart from a plain close at a glance.
    string LineDetail(TaskItem task, bool withQuestion) =>
        task.SnoozedUntil.Match(
            until => string.Join(" · ", new[] { $"Snoozed {TaskSnooze.UntilText(until.ToLocalTime(), now().ToLocalTime())}", FloatingBar.DetailOf(task, withQuestion: withQuestion) }.Where(part => part.Length > 0)),
            () => tasks.Board.DuplicateTarget(task).Match(
                original => string.Join(" · ", new[] { $"{TaskViews.DuplicateName} of {FloatingBar.FirstLine(original.Title)}", FloatingBar.DetailOf(task, withQuestion: withQuestion) }.Where(part => part.Length > 0)),
                () => FloatingBar.DetailOf(task, withQuestion: withQuestion)));

    // THE QUESTION'S COMMENT IN THE THREAD (task 968c2216): the comment TaskBoard.Ask wrote for the question the task waits
    // on now, or none. It is the thread's LATEST question comment, unsettled, holding the very question on the line: an
    // older question replaced by a newer one is history, and a question asked before questions went into the thread has
    // no comment at all, so its line keeps showing it whatever the thread does.
    static Maybe<Guid> LiveQuestionComment(TaskItem task) =>
        task is { Status: TaskStatus.WaitingOnYou, Question.HasValue: true }
        && task.Comments.LastOrDefault(c => c.Asks) is { Settled.HasValue: false } asked
        && asked.Markdown == task.Question.Value
            ? asked.Id
            : Maybe<Guid>.None;

    // THE STATUS LINES IN THE CHAT (Deskbar task 7cbffc3d; Petre: "it should be recorded and shown on the task, what I did
    // and when, or what closed or opened it"). The task's comments, with a centred Deskbar line for each status change
    // that matters to a reader (TaskStatusLog.Shown, option A of the mockup: closed, reopened, Done, Backlog) put in among
    // them by time: before the first comment written after it. Drawn from the status log rather than written into the
    // thread as comments, so they wake no session, count toward no comment total and need no settling; and every change
    // logged since task 521d2b07 shows, attributed or not.
    IReadOnlyList<TaskCommentView> ThreadOf(TaskItem task, Maybe<Guid> liveQuestion)
    {
        var comments = task.Comments.Select(c => CommentView(c, liveQuestion)).ToArray();
        var slots = TaskStatusLog.ShownOf(task.StatusLog).Select(change => StatusView(task.Id, change))
            .ToLookup(line => Array.FindIndex(comments, c => c.At > line.At) is var i and >= 0 ? i : comments.Length);
        return comments.SelectMany((comment, i) => slots[i].Append(comment)).Concat(slots[comments.Length]).ToArray();
    }

    // One status change as the chat's centred Deskbar line ("Closed by you · 14:02"). IsStatus gives it no Settle or Edit
    // button and keeps it out of the List thread's fold count. Its id is its own and stable across redraws (the task's id
    // and the change's moment, hashed): the session stream keys every comment by id (ChatStreamPanel), so lines sharing
    // one id would collide there.
    TaskCommentView StatusView(Guid taskId, StatusChange change)
    {
        var at = change.At.ToLocalTime();
        var id = new Guid(System.Security.Cryptography.MD5.HashData(
            System.Text.Encoding.UTF8.GetBytes($"status:{taskId}:{change.At.UtcTicks}:{change.From}:{change.To}")));
        return new TaskCommentView(id, "Deskbar", false, WhenOf(change.At), TaskStatusLog.Line(change))
        {
            Who = CommentAuthor.Deskbar,
            Time = at.ToString("HH:mm"),
            Day = DayOf(at.Date, now().ToLocalTime().Date),
            FullWhen = at.ToString("d MMM yyyy HH:mm"),
            At = change.At,
            IsStatus = true,
        };
    }

    // A moment as the chip's tooltip says it after "at": "14:02" today, "14:02 on 4 Dec" another day.
    string TipWhen(DateTimeOffset moment) =>
        moment.ToLocalTime() is var at && now().ToLocalTime().Date == at.Date ? at.ToString("HH:mm") : at.ToString("HH:mm 'on' d MMM");

    // A moment as a comment's time reads: the clock alone today, with the day before it otherwise.
    string WhenOf(DateTimeOffset moment) =>
        moment.ToLocalTime() is var at && now().ToLocalTime().Date == at.Date ? at.ToString("HH:mm") : at.ToString("d MMM HH:mm");

    TaskCommentView CommentView(TaskComment comment, Maybe<Guid> liveQuestion)
    {
        var at = comment.At.ToLocalTime();
        var today = now().ToLocalTime().Date == at.Date;
        // Four authors: a session ("Claude"), the manager ("Manager"), Deskbar itself (its resume, stop and failure lines) and Petre ("you").
        // Only his own can be edited, so Deskbar's line no longer offers him an Edit as if he had written it.
        // "A session" is ByClaude, not BySession (Deskbar task 3615a3f9): a session's `task comment` by id is stored with no
        // session id but marked FromClaude, and it used to be drawn as his blue "you" bubble, with an Edit, on a thread he
        // never wrote in.
        return new TaskCommentView(comment.Id, comment.ByClaude ? "Claude" : comment.ByDeskbar ? "Deskbar" : comment.ByManager ? "Manager" : "you", comment.ByClaude,
            today ? at.ToString("HH:mm") : at.ToString("d MMM HH:mm"), comment.Markdown)
        {
            Settled = comment.Settled.HasValue,
            Editable = comment.SessionId.HasNoValue && !comment.FromClaude,
            // The chat thread (task 39bc9c4d): the side and colour come from the author, the date moves to a day line
            // above the first comment of each day, and each bubble keeps only its time.
            Who = comment.ByClaude ? CommentAuthor.Claude : comment.ByDeskbar ? CommentAuthor.Deskbar : comment.ByManager ? CommentAuthor.Manager : CommentAuthor.You,
            Time = at.ToString("HH:mm"),
            Day = DayOf(at.Date, now().ToLocalTime().Date),
            FullWhen = at.ToString("d MMM yyyy HH:mm"),
            // The question the task waits on now (task 968c2216): drawn in the question's orange, and while the thread
            // shows it the open line leaves the question off (TasksWindow).
            AsksNow = liveQuestion.HasValue && liveQuestion.Value == comment.Id,
            Asks = comment.Asks,
            At = comment.At,
            // Deskbar's offer to move the task (Deskbar task bfa53bb3): the workspace it names, which the page puts on the
            // Move button while the offer is unsettled.
            // A workspace deleted since has no name to show and nowhere to move to: the line is then a plain Deskbar line.
            MoveOffer = comment.OffersMove.HasValue && manager.State.Workspaces.Any(w => w.Id == comment.OffersMove.Value)
                ? NameOf(comment.OffersMove)
                : null,
            // Deskbar already moved the task (Deskbar task 19b09bce): the named workspace is where it came from, so the
            // button reads "Move back to …".
            MoveBack = comment.MovedHere,
            // His comment's held, sent or read mark (Deskbar task 3fa342e8).
            Mark = comment.Delivery.HasValue ? comment.Delivery.Value : null,
        };
    }

    // How a day line names a day: "Today", "Yesterday", "25 Nov" this year, "25 Nov 2025" before it.
    internal static string DayOf(DateTime day, DateTime today) =>
        day == today ? "Today"
        : day == today.AddDays(-1) ? "Yesterday"
        : day.Year == today.Year ? day.ToString("d MMM")
        : day.ToString("d MMM yyyy");

    // Where a new task goes unless Petre picks another: the workspace the filter names, or with none the one in front,
    // a throwaway taken back to the workspace it came from (TaskWorkspaceId, task 81f2c1ae).
    TaskPlaceChoice AddTargetOf(TaskWorkspaceFilter shown) =>
        shown.Any ? PlaceOf(manager.TaskWorkspaceId) : PlaceOf(shown.Workspace);

    // The same, now: read at the new-task window's open, not from the last drawn view, which a desktop switch while the
    // panel was closed (or not redrawn) leaves behind.
    TaskPlaceChoice DefaultAddTarget() => AddTargetOf(Resolve(where));

    // A workspace as a chip: its name and lane colour, or "none". A workspace that no longer exists reads as none, the
    // way TaskService.Prune will soon make it.
    TaskPlaceChoice PlaceOf(Maybe<Guid> workspace) =>
        workspace.Bind(id => manager.State.Workspaces.TryFirst(w => w.Id == id))
            .Map(w => new TaskPlaceChoice(w.Id, w.Name, colourOf(w.Id)))
            .GetValueOrDefault(new TaskPlaceChoice(Maybe<Guid>.None, "none", null));

    // "Assigned: all", "Assigned: me" or "Assigned: Claude" (Ruling 57).
    string AssigneeFilterLabel() =>
        assigneeFilter.Kind.Match(kind => kind == AssigneeKind.Me ? "Assigned: me" : "Assigned: Claude", () => "Assigned: all");

    // "Workspace: all" or "Workspace: Sparrow". Under the "Current workspace" checkbox it names the workspace in front, so
    // the label says which tasks show now; the ticked box beside it says they will change with the next switch.
    // Under the Inbox's group button (task 6f96cb6e) it names the group.
    string WorkspaceFilterLabel(TaskWorkspaceFilter shown) =>
        shown.Any ? "Workspace: all"
        : shown.Group.HasValue ? $"Workspace: {CurrentGroup().Map(g => g.Name).GetValueOrDefault("group")}"
        : $"Workspace: {PlaceOf(shown.Workspace).Name}";

    static string FilterName(TaskFilter shown) => shown switch
    {
        TaskFilter.Open => "Open",
        TaskFilter.WaitingOnYou => TaskViews.StatusName(TaskStatus.WaitingOnYou),
        TaskFilter.Done => TaskViews.StatusName(TaskStatus.Done),
        TaskFilter.InProgress => TaskViews.StatusName(TaskStatus.InProgress),
        TaskFilter.Backlog => TaskViews.StatusName(TaskStatus.Backlog),
        TaskFilter.Snoozed => "Snoozed",
        TaskFilter.WaitingOnOthers => TaskViews.StatusName(TaskStatus.WaitingOnOthers),
        TaskFilter.OpenAndClosed => "Open and closed",
        _ => TaskViews.StatusName(TaskStatus.Closed),
    };

    static string EmptyText(TaskFilter shown) => shown switch
    {
        TaskFilter.Open => "Nothing open. \"+ Add\" writes a new task.",
        TaskFilter.WaitingOnYou => "Nothing is waiting on you.",
        TaskFilter.Done => "Nothing done and waiting to be closed.",
        TaskFilter.InProgress => "Nothing in progress.",
        TaskFilter.Backlog => "Nothing in the backlog.",
        TaskFilter.Snoozed => "Nothing snoozed. Every task is back in view.",
        TaskFilter.WaitingOnOthers => "Nothing waits on others.",
        TaskFilter.OpenAndClosed => "No tasks, open or closed.",
        _ => "Nothing closed.",
    };

    // THE PROBLEM FOLLOWS THE LAST ACTION: its refusal, or nothing once one works. WHERE it shows depends on what the
    // action was on (task 41f08dba; Petre, of "Close its open subtask first" at the top of the panel: "show error on the
    // task, not at the top of the bar"):
    //   - on one task (`task`, a task that still exists): on that task's line in the panel, under its title, and on that
    //     task's window's problem line. Other task windows show nothing, since the refusal is not theirs.
    //   - on no task (the new-task window's note, which its window says too; the manager; the Matrix switch), or on a task whose line the panel is not
    //     showing (filtered out, folded under its parent, the Stats view): on the panel's problem line at the top, as
    //     every refusal did before, so it is never shown nowhere. Task windows show it too in that case, as before.
    // A refusal on the line redraws the panel when it comes or goes, since a refusal changes nothing on the board and so
    // pulses no redraw of its own.
    Result Report(Result result, Guid? task = null)
    {
        var refused = result.IsFailure && task is { } id && tasks.Board.Tasks.Any(t => t.Id == id)
            ? ((Guid Task, string Text)?)(id, result.Error)
            : null;
        // On the line only where the panel draws that line; otherwise the top line, so the refusal is seen somewhere. A
        // closed panel draws nothing yet: the refusal waits on the line for nothing (OpenFresh clears it) and shows in the
        // task's window, where the action came from.
        var onLine = refused is { } r && (!window.IsOpen || Draws(View(), r.Task));
        var before = lineProblem;
        lineProblem = onLine ? refused : null;
        if (before != lineProblem) Refresh();
        var top = result.IsFailure && !onLine ? result.Error : null;
        window.ShowProblem(top);
        taskWindows.ToList().ForEach(pair => pair.Value.ShowProblem(top ?? (refused is { } own && own.Task == pair.Key ? own.Text : null)));
        return result;
    }

    // The task a comment is on, for a comment's Edit and Settle: their refusal shows on that task's line. Null for a
    // comment no task has (gone meanwhile), whose refusal goes to the top line.
    Guid? TaskOfComment(Guid comment) =>
        tasks.Board.Tasks.FirstOrDefault(t => t.Comments.Any(c => c.Id == comment))?.Id;

    // Whether the panel's view draws the task's line: a line of the List or of the Matrix (whichever is shown), or a
    // subtask drawn as a full line inside its parent's open thread (SubtaskView.Row, task 249a1e8a). The Stats view draws no line.
    static bool Draws(TasksView view, Guid id) =>
        view.Stats is null
        && (view.Matrix ? view.Cells.SelectMany(c => c.Rows) : view.Groups.SelectMany(g => g.Rows)).Any(row => RowDraws(row, id));

    static bool RowDraws(TaskRowView row, Guid id) =>
        row.Id == id || row.Subtasks.Any(sub => sub.Row is { } inPlace && RowDraws(inPlace, id));
}

// What the window draws, resolved here so the window never looks anything up.

/// <summary>A filter chip: which filter, its words with the count ("Open 9"), whether it is on, and whether it asks
/// something of Petre (Waiting on you with anything in it, drawn orange).</summary>
/// <summary>One machine chip of the Inbox's workspace row (Deskbar task 5602b339): the machine, its name, how many tasks run there, and whether it is the filter in force.</summary>
internal sealed record MachineChip(Machine Machine, string Name, int Count, bool On);

internal sealed record TaskFilterChip(TaskFilter Filter, string Label, bool On, bool Asks);

/// <summary>A workspace as a chip or a menu item: its id (none for "none"), its name and its lane colour.</summary>
// `SortOut` (sort-out session design), always with no workspace: on the add chip's choice, the "Sort it out" target, which
// starts the sort-out session on the note; on a row's place (TasksBoard.RowOf), a task a sort-out session is filing now,
// whose chip then reads "sorting out".
internal sealed record TaskPlaceChoice(Maybe<Guid> Workspace, string Name, Brush? Colour, bool SortOut = false);

/// <summary>One comment: "Claude" or "you", its time as shown, and its markdown.</summary>
internal sealed record TaskCommentView(Guid Id, string Author, bool ByClaude, string When, string Markdown)
{
    /// <summary>Settled (Ruling 62): kept, but folded away behind the thread's "N settled comments" line.</summary>
    public bool Settled { get; init; }

    /// <summary>Petre's own comment, the only kind with an Edit button (Ruling 58); not a session's, not Deskbar's.</summary>
    public bool Editable { get; init; }

    /// <summary>Who wrote it, which decides the comment's side and colour in the chat thread (task 39bc9c4d, ChatThread).</summary>
    public CommentAuthor Who { get; init; } = CommentAuthor.You;

    /// <summary>Its clock time alone ("16:41"): the thread's day lines carry the date (ChatThread.WithDays).</summary>
    public string Time { get; init; } = "";

    /// <summary>The day it was written, as the day line reads: "Today", "Yesterday", "25 Nov", or "25 Nov 2025" in another year.</summary>
    public string Day { get; init; } = "";

    /// <summary>The full date and time, the tooltip of the time under a bubble.</summary>
    public string FullWhen { get; init; } = "";

    /// <summary>
    /// The question the task waits on now, as TaskBoard.Ask wrote it into the thread (task 968c2216): drawn in the
    /// question's orange, and the open line leaves its question off while the thread shows this comment.
    /// </summary>
    public bool AsksNow { get; init; }

    /// <summary>A question an ask wrote into the thread, now or before (TaskComment.Asks): a bubble even when Deskbar asked it.</summary>
    public bool Asks { get; init; }

    /// <summary>
    /// What the line under its bubble says: its author and time ("you · 21:21"), its time alone ("21:15"), or nothing,
    /// its time shown beside the bubble on hover. Named for the last bubble of a run by one author (task 85218923), and
    /// for the others Bare when the next one came within a few minutes, Timed when later (task da1e1188, "you and time,
    /// both can be merged"). ChatThread.Grouped sets it; ChatThread.WithDays calls that.
    /// </summary>
    public BubbleSign Sign { get; init; } = BubbleSign.Named;

    /// <summary>The moment it was written: where it goes among a session's messages and steps (ClaudeChatStream).</summary>
    public DateTimeOffset At { get; init; }

    /// <summary>
    /// Deskbar's offer to move the task to another workspace (Deskbar task bfa53bb3, TaskComment.OffersMove): that
    /// workspace's name, or null for any other comment. While the offer is unsettled the page draws "Move to …" and
    /// "Keep it here" under it.
    /// </summary>
    public string? MoveOffer { get; init; }

    /// <summary>
    /// Deskbar has already moved the task (Deskbar task 19b09bce, TaskComment.MovedHere), and <see cref="MoveOffer"/> names
    /// the workspace it came from: the button reads "Move back to …" rather than "Move to …".
    /// </summary>
    public bool MoveBack { get; init; }

    /// <summary>
    /// Where his own comment stands on its way to the session (Deskbar task 3fa342e8, TaskComment.Delivery): held, sent or
    /// read, with when, or none (not his, or nothing has acted on it). ChatThread draws it under the bubble, a shape and
    /// its word together: a clock and "held until the limits are back", one tick and "sent, not read yet", two ticks and
    /// "read 15:10".
    /// </summary>
    public CommentDelivery? Mark { get; init; }

    /// <summary>
    /// A status change drawn as a Deskbar line (Deskbar task 7cbffc3d, TasksBoard.ThreadOf), not a comment: the List's
    /// thread folds its earlier comments by count, and these must not push a comment out of the few it shows.
    /// </summary>
    public bool IsStatus { get; init; }
}

/// <summary>What the small line under a chat bubble says (ChatThread.Grouped decides it, task da1e1188).</summary>
internal enum BubbleSign
{
    /// <summary>"you · 21:21": the last bubble of a run by one author, or a bubble alone.</summary>
    Named,
    /// <summary>"21:15": a bubble inside a run whose next bubble came more than a few minutes later.</summary>
    Timed,
    /// <summary>No line: a bubble inside a run whose next bubble came within a few minutes; its time shows beside it on hover.</summary>
    Bare,
}

/// <summary>A comment's author, as the chat thread tells them apart (task 39bc9c4d).</summary>
internal enum CommentAuthor
{
    /// <summary>Petre: the right side, in blue.</summary>
    You,
    /// <summary>A Claude session: the left side, warm, named.</summary>
    Claude,
    /// <summary>The manager session: the left side, named in its violet.</summary>
    Manager,
    /// <summary>Deskbar itself (resumed, stopped, set aside): a small centred event line, not a bubble.</summary>
    Deskbar,
}

/// <summary>
/// One line: the task's title and detail (the question while it waits, else its status line, plus "no live session"),
/// its status, whether it is Claude's, its sessions in words with how many there are and how many are live, its
/// workspace, its comment count, whether its thread is open (and the thread when it is), and whether it was just
/// closed and waits out its undo window.
/// </summary>
internal sealed record TaskRowView(Guid Id, string Title, string Detail, TaskStatus Status, bool Claudes, string Sessions, int SessionCount, int LiveCount,
    TaskPlaceChoice Place, int CommentCount, bool Expanded, bool Closing, IReadOnlyList<TaskCommentView> Comments)
{
    /// <summary>
    /// The detail without the question, for an open line whose thread shows the question (task 968c2216, Petre: "when i
    /// open chat, hide the question from the main bar, show it when i collapse it"). Null while the task has no question
    /// comment in its thread to stand in for it, and then the line keeps <see cref="Detail"/> open or not.
    /// </summary>
    public string? DetailInThread { get; init; }

    /// <summary>
    /// The latest status change, who made it and why ("Closed by Claude at 11:06 as a duplicate of ..."), the status chip's
    /// tooltip (Deskbar task 7cbffc3d, TaskStatusLog.Tip); null when the task has no logged change.
    /// </summary>
    public string? StatusTip { get; init; }

    /// <summary>When the task appeared, for its age (TaskAge), which the window rewrites in place once a minute.</summary>
    public DateTimeOffset Created { get; init; }

    /// <summary>Who the task is on (Ruling 57): the assignee column and the "Assign to" menu's tick.</summary>
    public Assignee Assignee { get; init; } = Assignee.Me;

    /// <summary>Petre's own markdown under the title (Ruling 58), "" for none.</summary>
    public string Description { get; init; } = "";

    /// <summary>
    /// The context and decisions text the task's session wrote with `task brief` (TaskItem.Brief), shown read only under the
    /// description on the task's page (spec docs/superpowers/specs/2026-12-10-task-issue-design.md), with when it was set.
    /// Null for none.
    /// </summary>
    public TaskBrief? Brief { get; init; }

    /// <summary>The title he typed before a session renamed the task (TaskItem.FirstWords, task e487e2e6), "" for none.</summary>
    public string FirstWords { get; init; } = "";

    /// <summary>
    /// The answers the session offered with the question this task waits on now (TaskItem.QuestionOptions, AnswerOptions),
    /// in its order, empty for none. A later drawing makes them buttons and hands the SAME list back to
    /// <see cref="TasksBoard.AnswerWithOption"/>, which refuses a click on a list that is no longer the task's.
    /// </summary>
    public IReadOnlyList<string> QuestionOptions { get; init; } = [];

    /// <summary>Whether the task waits on the user for a deploy hand-over, not a question (TaskItem.AwaitsDeploy, task a87891ca).</summary>
    public bool AwaitsDeploy { get; init; }

    /// <summary>Whether the task's question only asks for a pull request's merge (AskedPullRequests.AsksMerge, task b99e5596).</summary>
    public bool AsksMerge { get; init; }

    /// <summary>Whether one of the task's own pull requests is open by GitHub's last answer (InboxTabs.HasOpenPullRequest).</summary>
    public bool WaitsForMerge { get; init; }

    /// <summary>
    /// What the page's header says in place of "Claude is idle" while a comment of the user's that the session took started
    /// no turn (task 9174d637, TaskService.NotPickedUpWords); null when none.
    /// </summary>
    public string? NotPickedUp { get; init; }

    /// <summary>
    /// What its session waits for while Deskbar follows the runs on one of its merges (task 6467ebcd, RepoWatch.RunWaitOf):
    /// the page's header and the Inbox line's tooltip say it in place of "Claude is idle"; null when no merge is followed.
    /// </summary>
    public RunWait? WaitsForRuns { get; init; }

    /// <summary>The task's two flags (Task 12), drawn as the line's toggles.</summary>
    public bool Important { get; init; }

    public bool Urgent { get; init; }

    /// <summary>When a snoozed task comes back (task 6da8d7eb), or null while it is awake: the snooze button's lit state.</summary>
    public DateTimeOffset? SnoozedUntil { get; init; }

    /// <summary>Whether the task is pinned to the top of the Inbox (task be98c892): the menu's "Pin to top" or "Unpin".</summary>
    public bool PinnedOnTop { get; init; }

    /// <summary>
    /// Whether other people or their Deskbars are involved in the task (Deskbar task f196b3b9, TaskItem.WithOthers):
    /// its Inbox mark tile wears the others rose edge and, while it asks, the person mark instead of the "?" bubble.
    /// </summary>
    public bool WithOthers { get; init; }

    /// <summary>
    /// The other people on the task (Deskbar task 6808d744, TaskItem.People): the inbox line opens its title with them
    /// (<see cref="PeopleLabel"/>), the task window's Details lists each as "Full Name (login)".
    /// </summary>
    public IReadOnlyList<TaskPerson> People { get; init; } = [];

    /// <summary>The names the inbox line puts before the title (TaskPeople.Label); empty for a task with nobody else.</summary>
    public string PeopleLabel => TaskPeople.Label(People);

    /// <summary>
    /// Whether the task is a priority task (Deskbar task 861bbb5a, TaskItem.Priority): the page's "Priority" checkbox, the
    /// line menu's item and the orange arrow on its line.
    /// </summary>
    public bool Priority { get; init; }

    /// <summary>
    /// Whether the task is evergreen (Deskbar task 8e5b3ab2, TaskItem.Evergreen): the page's "Evergreen" checkbox and the
    /// line menu's item. While set, no tick, "Close task" button or "Close when finished" is drawn; Close stays in the menu.
    /// </summary>
    public bool Evergreen { get; init; }

    /// <summary>
    /// Whether "Close when finished" is pressed on the task (Deskbar task 4283d685, TaskItem.CloseWhenFinished): its page's
    /// button then reads "Keep open", which takes the mark back.
    /// </summary>
    public bool CloseWhenFinished { get; init; }

    /// <summary>The task's repeat (task 0b78269e) as `task repeat` takes it ("daily 09:00"), or null: the "Repeat" menu's tick.</summary>
    public string? RepeatText { get; init; }

    /// <summary>The same schedule in words ("every day at 09:00"), or null: for the line's repeat mark (Task 9).</summary>
    public string? RepeatLabel { get; init; }

    /// <summary>When the next run is due (TaskItem.NextRun), or null.</summary>
    public DateTimeOffset? NextRun { get; init; }

    /// <summary>The model the repeat's runs use (TaskRepeat.Model), or null: the repeat mark's tooltip names it (Task 9).</summary>
    public string? RepeatModel { get; init; }

    /// <summary>
    /// The pull requests the task's sessions opened (task e7aa49b1, TaskItem.PullRequests), oldest first: the task window's
    /// "Pull requests" section, one link each.
    /// </summary>
    public IReadOnlyList<PullRequestLink> PullRequests { get; init; } = [];

    /// <summary>
    /// What GitHub last said about each of <see cref="PullRequests"/> (TaskService.StateOf), keyed by PullRequestLink.Key.
    /// Only the pull requests whose state is known are in it: the page header's chip says the state in words
    /// (InboxTabs.PullRequestChipLabel), and a pull request not in here draws its bare label.
    /// </summary>
    public IReadOnlyDictionary<string, PullRequestState> PullRequestStates { get; init; } = System.Collections.Immutable.ImmutableDictionary<string, PullRequestState>.Empty;

    /// <summary>
    /// The GitHub issues Deskbar watches for the task (task 4c1efc97, TaskItem.Issues), oldest first: a chip each beside
    /// the pull requests on its page, and the task window's "Issues" section.
    /// </summary>
    public IReadOnlyList<TaskIssue> Issues { get; init; } = [];

    /// <summary>
    /// What the task's Claude sessions spent on it (task b0fd7957, TaskItem.Cost): the task window's cost chip. Null until
    /// the transcript scan has counted a call for it.
    /// </summary>
    public TaskCost? Cost { get; init; }

    /// <summary>
    /// The task's deploy pull requests (task 1565789d, TaskItem.DeployPullRequests), oldest first: the task window lists
    /// them in a section of their own, so the deploy step is told apart from the task's own work.
    /// </summary>
    public IReadOnlyList<PullRequestLink> DeployPullRequests { get; init; } = [];

    /// <summary>
    /// Whether the change is built as far as the deploy pull requests tell (task 1565789d, DeployWait.Built): null when the
    /// task has none, so the Inbox page's track leaves the Built step out.
    /// </summary>
    public bool? DeployBuilt { get; init; }

    /// <summary>
    /// When the task owns a red main's fix (Deskbar task ac76f81c, RedMainFixes): the words its Inbox line leads with under
    /// Fixes red main, "Fixes red main · 3 tasks wait". Null for every other task.
    /// </summary>
    public string? RedMainFix { get; init; }

    /// <summary>
    /// When one of the task's pull requests is red while its main is red and another task fixes main (Deskbar-reports #169,
    /// RedMainWaits): the line's lead words, "Red with main · fix Deskbar #1994 waits for your merge", and the fixing task
    /// for the page's band. Null for every other task.
    /// </summary>
    public RedWithMainView? RedWithMain { get; init; }

    /// <summary>
    /// Whether a Done task's change runs in this Deskbar yet (task 8470d176, RunningChanges): Shipping draws the hollow
    /// ring and the outlined "Merged" chip, and the Note goes in the line's tooltip. None for anything it cannot tell.
    /// </summary>
    public TaskDelivery Delivery { get; init; } = TaskDelivery.None;

    /// <summary>
    /// Whether the line's menu offers "Mark deployed" (task 8470d176, phase 2; TaskService.CanMarkDeployed): the change is
    /// merged, and a recorded pull request outside this build's repository has no deploy reported yet.
    /// </summary>
    public bool CanMarkDeployed { get; init; }

    public Quadrant Quadrant => QuadrantOf.Flags(Important, Urgent);

    /// <summary>
    /// The goal the task is linked to (goals plan, Task 6), for the "Goal" menu: its check mark, and the goal itself when
    /// the menu would not otherwise list it (review M6). Null for no goal. Not drawn on the line, so not in the window's
    /// redraw signature.
    /// </summary>
    public GoalChoice? Goal { get; init; }

    /// <summary>
    /// The task's sessions as its open thread lists them (Task 9): newest first, each working, idle, ended or expired.
    /// Empty while the thread is closed.
    /// </summary>
    public IReadOnlyList<SessionView> SessionList { get; init; } = [];

    /// <summary>
    /// Whether one of the listed sessions is still running, working or idle (task 9b6275bc; Petre, on a thread that
    /// showed an idle session's Open and the start button under it: "do i need start claude on this when there's an
    /// open session?"). While one is, the task's window (TaskDetailWindow) leaves "Start Claude on this" out: the
    /// session's Open is the way in, and a second session beside a running one is rarely meant (`deskbar task start`
    /// still does it). Once every session has ended or expired the window's button is back, for a fresh start. The
    /// thread in the tasks panel no longer reads this: it goes by HasSessionToOpen below, which keeps the start button
    /// away for an ended session too (task 5e02e99f).
    /// </summary>
    public bool HasOpenSession => SessionList.Any(s => s.State is SessionState.Working or SessionState.Idle);

    /// <summary>
    /// Whether "Open Claude" has a session it can open (task 5e02e99f): the session it goes to, a running one first and
    /// else the newest, is anything but expired. An ended one counts, since Open Claude resumes it. False for a task with
    /// no session and for one whose session to go to has lost its transcript, and those are the two cases where the
    /// thread offers "Start Claude on this" instead: the thread's row of buttons has ONE Claude button, never both
    /// (TasksWindow.ThreadActions).
    /// </summary>
    //
    // NEARLY TaskViews.SessionToGoTo's order, not the same one. That sorts by the hooks' word (TaskSession.IsLive), this
    // by the listed state, which is all a SessionView carries. The two agree once TaskBoard.Reconcile has ended the
    // sessions the list no longer shows, which every readable poll does. In the one poll between, on a task with two or
    // more sessions, the button can be judged on a different session than the click goes to; each session line has its
    // own Open then (two or more sessions), so there is a way round, and the next poll puts it right.
    public bool HasSessionToOpen => HasSessionIn(SessionList);

    /// <summary>HasSessionToOpen's rule over any list of sessions, for TasksBoard's default OpensSession.</summary>
    public static bool HasSessionIn(IReadOnlyList<SessionView> sessions) =>
        (sessions.FirstOrDefault(s => s.State is SessionState.Working or SessionState.Idle) ?? sessions.FirstOrDefault())
            is { State: not SessionState.Expired };

    /// <summary>
    /// Whether Open Claude on this line can open anything (task 6a57f59b): a Claude task whose session to go to is running
    /// or can be resumed (ClaudeTaskActions.CanOpen in the app). Set on every line, open or not, unlike SessionList. The
    /// line's Claude icon, its menu and its thread offer Open Claude when it is true, and Start Claude on this when it is
    /// not (TasksWindow.OpensClaude, StartsClaude).
    /// </summary>
    public bool OpensSession { get; init; }

    /// <summary>
    /// The line menu's sort-out item (sort-out session design, step 9; Core's SortOutSession.MenuText): "Sort it out" on a
    /// free note no session ever joined, "Sort it out again" on one that had a session, null where it is not offered (a
    /// task on a workspace, a finished one, or one with an ordinary live session, which the flag would brief as a
    /// sort-out session). Shown only while the panel can start one (TasksWindowActions.SortOut).
    /// </summary>
    public string? SortOutMenuText { get; init; }

    /// <summary>
    /// Whether the Stop button has something to stop (task e58a63c4, ClaudeTaskActions.CanStopTurn in the app): a background
    /// session of the task that Claude is working in. Set on every open line, since the Inbox line's hover strip shows it.
    /// </summary>
    public bool StopsClaude { get; init; }

    /// <summary>
    /// Whether the line's menu offers "Start anyway" (task baf83d68): Deskbar is holding the task back, by Petre's hold, the
    /// 85% reserve stop, or the pace or the cap (ClaudeSessions.WaitsToGo in the app), or the task is a click-made one
    /// still waiting for its claim (TaskItem.Unclaimed, final review of PR 2, M12: the way out of a Start whose claim lost).
    /// </summary>
    public bool StartsAnyway { get; init; }

    /// <summary>
    /// Whether the line's menu offers "Hold" (task baf83d68): an open Claude task with a session or a waiting start Deskbar
    /// can hold, not held already (ClaudeSessions.CanHold in the app).
    /// </summary>
    public bool Holds { get; init; }

    /// <summary>
    /// Whether the line's menu offers "Hold until the limits are back" (task baf83d68): as Holds, while something limits
    /// Deskbar's own work and the task is not already held that way (ClaudeSessions.CanHold with untilLimits in the app).
    /// </summary>
    public bool HoldsUntilLimits { get; init; }

    /// <summary>
    /// How many sessions "End all sessions (N)" would end (Deskbar-reports #32, ClaudeTaskActions.Endable in the app): live
    /// or listed by Claude Code, and not ended by the user already. Both "⋯" menus offer the item only when it is above 0.
    /// </summary>
    public int EndableSessions { get; init; }

    /// <summary>
    /// How many of the task's live sessions Claude is working in right now (tasks panel plan, Task 8): the first that many
    /// live squares on the line wear a halo. From the board's `workingOf`, 0 with none or before the first agents list.
    /// </summary>
    public int WorkingCount { get; init; }

    /// <summary>
    /// The paired server a live session of the task runs on (Deskbar task 5602b339, HostFilter.HostOf), none while all run
    /// on this PC; with <see cref="HostMachine"/>, its machine name, drawn as a chip beside the session squares whose click
    /// lists only that server's tasks (TasksBoard.ShowOnServer).
    /// </summary>
    public Maybe<Guid> Host { get; init; }

    /// <summary>The machine name of <see cref="Host"/> ("the server" while unknown); null with no host.</summary>
    public string? HostMachine { get; init; }

    /// <summary>
    /// This PC's machine name while the task has a live session and every live one runs here, and only once a server is
    /// paired: then a session can run on either machine, so the task's page names this one in its header too (Deskbar task
    /// c853011f, "where is it running?"). Null with no server paired, no live session, or a session on a server
    /// (<see cref="HostMachine"/> names that one).
    /// </summary>
    public string? LocalMachine { get; init; }

    /// <summary>
    /// Whether Deskbar is taking a message to one of the task's sessions right now (task 573d3323, the board's
    /// `takingMessage`): from the comment until the session list can show it working. The page's mark reads it as working.
    /// </summary>
    public bool TakingMessage { get; init; }

    /// <summary>
    /// Whether the task works by its sessions' subagents alone, their own turns over (Deskbar task a4094a85, the board's
    /// `throughAgents`): the page's header says "Claude's agents are working" in place of "Claude is working".
    /// </summary>
    public bool ThroughAgents { get; init; }

    /// <summary>
    /// What an idle session of the task waits on, in words: "Command is running" or "Watching, wakes by itself" (Deskbar
    /// task a4094a85, the board's `waitsInBackground`), said in place of "Claude is idle"; null when it waits on nothing.
    /// </summary>
    public string? WaitsInBackground { get; init; }

    /// <summary>
    /// What Deskbar is doing to one of the task's sessions while it cannot run yet (Deskbar task 05ff383d, the board's
    /// `wakeStepOf`): compacting it before a resume, or waking it. The page's working line says it. Null when nothing is.
    /// </summary>
    public ClaudeWakeStep? WakeStep { get; init; }

    /// <summary>
    /// Whether a start of the task is in flight (task ef2b68c9, the board's `starting`): asked for, its session not yet
    /// found. The task's window shows "Claude is starting" where "Start Claude on this" would be, its "⋯" menu and the
    /// panel's line leave the item out, since a click then would only get the same session (ClaudeSessions.Launch).
    /// </summary>
    public bool Starting { get; init; }

    /// <summary>
    /// Subtasks (Petre's pick A): the parent's title when the task is a subtask, or null; drawn before the title ("↳ Parent
    /// › ", "↳ " on a slim line). In the redraw signature, so renaming the parent redraws its subtasks.
    /// </summary>
    public string? ParentTitle { get; init; }

    /// <summary>
    /// The parent's id when the task is a subtask, or null (task 54b39c4c): what the thread's "Subtask of" link, the
    /// menu's "Open parent" and the task window's Parent section open. Null exactly when ParentTitle is.
    /// </summary>
    public Guid? ParentId { get; init; }

    /// <summary>How many open subtasks the task has, drawn after its title ("· 2 subtasks"); 0 for none.</summary>
    public int SubtaskCount { get; init; }

    /// <summary>
    /// How many of its open subtasks hold its close back (TaskBoard.CloseHeldBy, task a718f630); 0 lets it close. Every
    /// tick, Close button and menu item gates on this, not on <see cref="SubtaskCount"/>: Done subtasks close with it.
    /// </summary>
    public int CloseHeldBy { get; init; }

    /// <summary>Whether Claude is still working on the task (TaskBoard.ClaudeStillWorking): its tick offers to stop it.</summary>
    public bool ClaudeWorking { get; init; }

    /// <summary>Whether the task is not finished (TaskService.Unfinished, task 579f2e4c): its tick asks before closing.</summary>
    public bool Unfinished { get; init; }

    /// <summary>Drawn right under its parent (TaskViews.UnderParents), so the arrow needs no parent's name.</summary>
    public bool Nested { get; init; }

    /// <summary>The task's subtasks while its thread is open, for the thread's list; empty while closed.</summary>
    public IReadOnlyList<SubtaskView> Subtasks { get; init; } = [];

    /// <summary>
    /// Every subtask of the task, open ones first (task f44b6ce4): while its thread is open, and in the Inbox for any open
    /// task that has subtasks (task acd0897e); empty otherwise. Unlike <see cref="Subtasks"/> nothing is taken out for
    /// being drawn elsewhere in the list: a task's page lists them all in its docked header, and its Inbox line lists them
    /// under its text (TasksWindow.SubtaskShelfOnLine).
    /// </summary>
    public IReadOnlyList<SubtaskView> PageSubtasks { get; init; } = [];

    /// <summary>
    /// The open ones of <see cref="PageSubtasks"/> (task 2106492b): what stands between the task and its close, the set
    /// Close's refusal names.
    /// </summary>
    public IReadOnlyList<SubtaskView> OpenSubtasks => PageSubtasks.Where(s => s.Status != TaskStatus.Closed).ToArray();

    /// <summary>The first line of the task a closed duplicate names (task links), or null: its status reads "Duplicate".</summary>
    public string? DuplicateOfTitle { get; init; }

    /// <summary>
    /// The id of the task a closed duplicate names, or null; filled with <see cref="DuplicateOfTitle"/>. Unlike Links it is on
    /// every row, not only an expanded one, so a task window's page header links the original too (task 3c6918f0).
    /// </summary>
    public Guid? DuplicateOfId { get; init; }

    /// <summary>
    /// The task whose work fixed this one (TaskItem.FixedBy, Deskbar task 29187cc1), or null: the "Fixed by" band at the
    /// top of its page. On every row, like DuplicateOfId.
    /// </summary>
    public TaskLinkView? FixedBy { get; init; }

    /// <summary>The tasks this one's work fixes (TaskBoard.FixesOf), open ones first: the "Fixes" band at the top of its page.</summary>
    public IReadOnlyList<TaskLinkView> Fixes { get; init; } = [];

    /// <summary>The task's links while its thread is open (task links), for the thread's list; empty while closed.</summary>
    public IReadOnlyList<TaskLinkView> Links { get; init; } = [];

    /// <summary>
    /// Why the last action on this task was refused (task 41f08dba, TasksBoard.lineProblem), or null: drawn in orange
    /// right under the title, so the refusal sits on the line it is about rather than at the top of the panel.
    /// </summary>
    public string? Problem { get; init; }
}

/// <summary>How a linked task stands to the task whose thread lists it (task links).</summary>
internal enum TaskLinkKind { DuplicateOf, Duplicate, Related, FixedBy, Fixes }

/// <summary>
/// A task's red pull request waiting on main's fix (Deskbar-reports #169, RedMainWaits): the line's words, the task fixing
/// main (its id and title, for the page's band), the fix pull request's label ("Deskbar #1994", null while it has none open)
/// and whether that task waits only on the user's merge. <paramref name="Merged"/>: the task's own pull request is merged and
/// its release waits for main (Deskbar-reports #172), so the band says that instead of "red with main".
/// </summary>
internal sealed record RedWithMainView(string Words, Guid FixerId, string FixerTitle, string? FixLabel, bool WaitsOnMerge, bool Merged = false);

/// <summary>
/// A linked task as a thread or the link picker lists it (task links): id, first line of its title, its status in words
/// ("Duplicate" for a closed duplicate), whether it is finished (done or closed, drawn dim) and how it is linked.
/// </summary>
internal sealed record TaskLinkView(Guid Id, string Title, string Status, bool Finished, TaskLinkKind Kind);

/// <summary>
/// A goal as the "Goal" menu and the goal filter list it: its id (none for "None"), its title and its period's kind in
/// words ("week" or "month"), shown dim beside the title. Goals have no colour, so the items are plain text.
/// </summary>
internal sealed record GoalChoice(Maybe<Guid> Goal, string Title, string Period);

/// <summary>One cell of the Matrix: its quadrant, its caption, its lines (the waiting ones first).</summary>
internal sealed record TaskCellView(Quadrant Quadrant, string Header, IReadOnlyList<TaskRowView> Rows);

/// <summary>One group under its caption: which group (Waiting on you, a quadrant, Closed), the caption, its lines.</summary>
internal sealed record TaskGroupView(TaskGroupKind Kind, string Header, IReadOnlyList<TaskRowView> Rows);

/// <summary>
/// Everything the window draws: the filter chips, the workspace filter (its label and its value), the workspaces for
/// its menus (WorkspaceChipMenu's entries), the groups, what an empty view says, and where a note added now would go.
/// </summary>
internal sealed partial record TasksView(IReadOnlyList<TaskFilterChip> Filters, string WorkspaceFilterLabel, TaskWorkspaceFilter Where,
    IReadOnlyList<WorkspaceChipMenu.Entry> Places,
    IReadOnlyList<TaskGroupView> Groups, string EmptyText, TaskPlaceChoice AddTarget)
{
    /// <summary>
    /// Whether the window shows the Matrix (Task 12) rather than the List; its four cells. Only while the panel is wide
    /// enough for it (MatrixAllowed), whatever AppState.TasksMatrix says.
    /// </summary>
    public bool Matrix { get; init; }

    /// <summary>Whether the panel is wide enough for the Matrix (TasksPanelLayout.MatrixAllowed): the List / Matrix switch shows only then.</summary>
    public bool MatrixAllowed { get; init; } = true;

    /// <summary>The name of the workspace in front, "No workspace" on an unnamed desktop: the Inbox's first scope button (task 6f96cb6e).</summary>
    public string HereName { get; init; } = "This workspace";

    /// <summary>The name of the group of the workspace in front, none when it stands alone: the Inbox's group button, drawn only then.</summary>
    public Maybe<string> HereGroup { get; init; }

    /// <summary>Whether the panel is narrow enough for slim lines (TasksPanelLayout.Slim; tasks panel plan, Task 8).</summary>
    public bool Slim { get; init; }

    public IReadOnlyList<TaskCellView> Cells { get; init; } = [];

    /// <summary>Ruling G1: whether the "Goal" menu and the goal filter show at all (a goal service and at least one goal).</summary>
    public bool ShowsGoals { get; init; }

    /// <summary>The "Goal" menu's goals: this month's then this week's open goals ("None" is the window's own first item).</summary>
    public IReadOnlyList<GoalChoice> Goals { get; init; } = [];

    /// <summary>The goal filter's goals, after its "All goals" and "No goal" (see TasksBoard.GoalChoices).</summary>
    public IReadOnlyList<GoalChoice> GoalFilterChoices { get; init; } = [];

    /// <summary>The goal filter in force, for its menu's check mark.</summary>
    public TaskGoalFilter GoalFilter { get; init; } = TaskGoalFilter.All;

    /// <summary>"Goal: all", "Goal: none" or "Goal: &lt;title&gt;"; "" while ShowsGoals is false.</summary>
    public string GoalFilterLabel { get; init; } = "";

    /// <summary>The "Assigned" filter in force (Ruling 57), and its toolbar label.</summary>
    public TaskAssigneeFilter AssigneeFilter { get; init; } = TaskAssigneeFilter.All;

    public string AssigneeFilterLabel { get; init; } = "Assigned: all";

    /// <summary>
    /// The search in force (Task 7), "" for none. The window never writes it back into its box, which is the box's own
    /// text: a redraw while Petre types must not touch the box (TasksWindow, "the search box").
    /// </summary>
    public string Search { get; init; } = "";

    /// <summary>
    /// Whether the "Text" tick beside the search box is on (task b1db5946, TasksBoard.SearchInText): the words are looked
    /// for in every text of a task, not only its title. Read from the saved panel state, so it holds with the box empty.
    /// </summary>
    public bool SearchesText { get; init; }

    /// <summary>Whether the "Closed" tick beside it is on (Deskbar task 43592bc5, TasksBoard.SearchInClosed), read from the saved panel state too.</summary>
    public bool SearchesClosed { get; init; }

    /// <summary>
    /// "the latest 200 of 2310 closed" while closed tasks are listed beside open ones and the older are left out
    /// (TaskViews.ClosedBesideOpen); "" otherwise. The Inbox says it after its Matches caption; the List's Closed caption has it in
    /// its own words.
    /// </summary>
    public string ClosedNote { get; init; } = "";

    /// <summary>
    /// The three-way Claude switch (task 10b49554): which part is on (Off for none), and how many tasks each part would
    /// show under every other filter: every task with a live session, the working ones, the idle ones.
    /// </summary>
    public ClaudeSessionFilter ClaudeFilter { get; init; }

    public int ClaudeCount { get; init; }

    public int ClaudeWorkingCount { get; init; }

    public int ClaudeIdleCount { get; init; }

    /// <summary>
    /// The "Waiting for merge" chip (Deskbar task 4d890f8c): whether it is on, and how many tasks it shows (or would show)
    /// under every other filter, the Claude switch's included.
    /// </summary>
    public bool WaitingForMerge { get; init; }

    public int WaitingForMergeCount { get; init; }

    /// <summary>
    /// The machine chips of the Inbox's workspace row (Deskbar task 5602b339): this PC first, then each paired server, with
    /// how many tasks run there; empty while no server is paired, and then no chip is drawn.
    /// </summary>
    public IReadOnlyList<MachineChip> Machines { get; init; } = [];

    /// <summary>
    /// The people chips of the Inbox's header (Deskbar task 8de0db06, Core's PersonFilter): everyone with a task to list, the
    /// most tasks first. Empty outside the Inbox and while no task is with anyone, and then the row is not drawn.
    /// </summary>
    public IReadOnlyList<PersonChip> People { get; init; } = [];

    /// <summary>Whether the "Subtasks" checkbox is ticked (task 173ef268): subtasks drawn under their parent, not folded.</summary>
    public bool ShowsSubtasks { get; init; } = true;

    /// <summary>
    /// Whether the Inbox's "By workspace" checkbox is ticked (task 522f234d): each section grouped by workspace under
    /// "Everywhere". Set by the Inbox's half of the board (TasksBoard.WithInbox); the List, Matrix and Stats never draw it.
    /// </summary>
    public bool GroupsByWorkspace { get; init; } = true;

    /// <summary>
    /// The workspaces folded in the Inbox (task 3bec9b6d), by InboxWorkspaceGroups.FoldKey: their lines are not drawn, only
    /// their captions. Set by the Inbox's half of the board (TasksBoard.WithInbox); empty wherever the Inbox is not drawn.
    /// </summary>
    public IReadOnlySet<Guid> FoldedWorkspaces { get; init; } = new HashSet<Guid>();

    /// <summary>
    /// Whether the Inbox's "Open in windows" checkbox is ticked (task 2d8215a1): a line's click or Enter opens the task in
    /// a window of its own instead of as a page in the panel. Set by the Inbox's half of the board (TasksBoard.WithInbox),
    /// so it is false wherever the Inbox is not drawn, and a click there does what it always did.
    /// </summary>
    public bool OpensTasksInWindows { get; init; }

    /// <summary>
    /// Whether the Inbox's "Claude lines on the bar" checkbox is ticked (task a0dabf4c): the bar draws Claude's tasks as
    /// lines rather than counting them in its kind buttons. Set by TasksBoard.WithInbox, like OpensTasksInWindows.
    /// </summary>
    public bool ShowsClaudeLinesOnBar { get; init; }

    /// <summary>The manager's open question (task 61e4d143), drawn as the violet line above the list; null for none.</summary>
    public ManagerAsk? ManagerAsks { get; init; }
    /// <summary>
    /// The Stats view's numbers while it shows in place of the List or the Matrix (task 521d2b07, TasksWindow.Stats.cs),
    /// null otherwise.
    /// </summary>
    public TaskStatsView? Stats { get; init; }

    /// <summary>The full line's resizable column widths (task 3df2d28f), as saved with the panel or the defaults.</summary>
    public TaskColumnWidths Columns { get; init; } = TaskColumnWidths.Default;

    /// <summary>
    /// How the lines are ordered inside each group and caption (task b6afd4f1, TaskSorts): the List's Cost and Age headers
    /// show it as an arrow, the Inbox's Sort button in words, and dragging a line is off while it is not your order.
    /// </summary>
    public TaskSort Sort { get; init; }
}

/// <summary>
/// Everything the window can ask for, handed over by the controller once. The window has no events of its own: a click
/// calls one of these. Rename, Comment and AddNote answer whether it worked, so the window knows whether to clear its
/// box; every refusal is shown by the controller on the problem line. ClosePanel is the toolbar's × and Alt+F4 (the
/// panel's Hide); ResizePanel is the grip's drag end, with the new width in DIPs (saved, and the panel re-docked at it).
/// They replaced Remember, which kept the floating window's place in AppState.TasksWindow (tasks panel plan, Task 6).
/// Search is the search box's text on every keystroke and FilterClaude a click on the three-way Claude switch (Task 7's
/// chip, split into Claude, working and idle by task 10b49554).
/// </summary>
internal sealed partial record TasksWindowActions(
    Action<Guid> Go,
    Action<Guid> Pick,
    Action<Guid> ToggleThread,
    Action<Guid> Close,
    Action<Guid> Undo,
    Action<Guid> Reopen,
    Action<Guid, TaskStatus> SetStatus,
    Func<Guid, string, bool> Rename,
    Func<Guid, string, string, bool> Edit,
    Func<Guid, string, bool> EditComment,
    Action<Guid, bool> SettleComment,
    Action<Guid, Maybe<Guid>> MoveTo,
    Action<Guid> Delete,
    Func<Guid, string, bool> Comment,
    // The new-task window's note: title, workspace, flags, and the writer of its description when it has one (none for a
    // plain note); the add's result, so the window can say why a refusal was one.
    Func<string, Maybe<Guid>, Quadrant, Func<Guid, Result<string>>?, Result> AddNote,
    Action<Guid, TaskFlag, bool> SetFlag,
    Action<Guid, Quadrant, TaskPlace> Place,
    Action<bool> ShowMatrix,
    Action<TaskFilter> Filter,
    Action<TaskWorkspaceFilter> FilterWorkspace,
    Action ClosePanel,
    Action<double> ResizePanel,
    Action<Guid, Maybe<Guid>> SetGoal,
    Action<TaskGoalFilter> FilterGoal,
    Action<Guid, Assignee> Assign,
    Action<TaskAssigneeFilter> FilterAssignee,
    Action<string> Search,
    Action<ClaudeSessionFilter> FilterClaude)
{
    /// <summary>"Start Claude on this" (Task 9): the line menu's item and the thread's button. None, neither shows.</summary>
    public Action<Guid>? StartClaude { get; init; }

    /// <summary>
    /// Send now under a comment of his held until the limits are back (Deskbar task 3fa342e8, TasksBoard.SendHeldNow), by
    /// the comment's id. None, a held comment shows its mark with no Send now.
    /// </summary>
    public Action<Guid>? SendHeldNow { get; init; }

    /// <summary>
    /// Asks whether a task's Sent comments have been taken yet (Deskbar task a34f181d, TaskService.CheckRead), by the task's
    /// id: the page asks on its transcript poll while one waits under its working line. None, the page waits for the waker's own look.
    /// </summary>
    public Action<Guid>? CheckRead { get; init; }

    /// <summary>
    /// "Start when there's room" (Deskbar task a535cefa): the line menu's item under Start Claude on this, a start that
    /// waits its turn for a free slot. None, the item does not show.
    /// </summary>
    public Action<Guid>? StartWhenRoom { get; init; }

    /// <summary>
    /// A comment box's "/" list (task 29bdd158, SkillCompletion), in the panel's threads and a task's own window: the
    /// Claude Code skills of the folder the task's comments reach (its latest session's). None, typing "/" lists nothing.
    /// </summary>
    public Func<Guid, Task<IReadOnlyList<SkillChoice>>>? TaskSkills { get; init; }

    /// <summary>
    /// A comment box's "@" list (task 3c321bab, SkillCompletion, ClaudeMentions): @browser and the subagents Claude Code
    /// lists where the task's comments go. None, typing "@" lists nothing.
    /// </summary>
    public Func<Guid, Task<IReadOnlyList<SkillChoice>>>? TaskMentions { get; init; }

    /// <summary>
    /// The new-task window's "Add and start Claude" (task 3c40dec9): AddNote's task, then "Start Claude on this" on it in
    /// the background; the add's result, a refusal with its reason. None, the button is not shown. The last argument is the
    /// window's "On this PC" box (Deskbar task 9f8b98d0): true pins the task to this PC before it starts (TaskItem.StartOn
    /// "here").
    /// </summary>
    public Func<string, Maybe<Guid>, Quadrant, Func<Guid, Result<string>>?, bool, Result>? AddNoteAndStartClaude { get; init; }

    /// <summary>
    /// Whether the new-task window offers "On this PC" beside "Add and start Claude" (Deskbar task 9f8b98d0): only while a
    /// server is paired, as "Start on ▸" shows only then. None (the tests, a copy without the link): never offered.
    /// </summary>
    public Func<bool>? StartHereOffered { get; init; }

    /// <summary>
    /// Whether Claude can start on a new task on this workspace (task 64c9eb8f's rule, ClaudeTaskActions.EnterStartsClaude:
    /// sessions on, Claude Code installed, a folder to start in). Where it says no, the new-task window shows no "Add and
    /// start Claude" and Shift+Enter adds a note. None: wherever AddNoteAndStartClaude is given.
    /// </summary>
    public Func<Maybe<Guid>, bool>? ClaudeStartsOn { get; init; }

    /// <summary>"+ New", "+ Add" and Shift+N: the new-task window (TasksBoard.OpenAddTask). None, they do nothing.</summary>
    public Action? OpenNewTask { get; init; }

    /// <summary>
    /// N in the panel: the keyboard to the bar's "Add to deskbar…" box, as a click in it gives it; false when the bar has
    /// no such box on show (its Tasks item hidden), and the panel opens the new-task window instead.
    /// </summary>
    public Func<bool>? TypeInBar { get; init; }

    /// <summary>
    /// A line menu's "Sort it out" or "Sort it out again" (TaskRowView.SortOutMenuText): the App's
    /// ClaudeTaskActions.StartSortOut on that task. None, the item is not shown.
    /// </summary>
    public Action<Guid>? SortOut { get; init; }

    /// <summary>The manager line's click (task 61e4d143): opens the manager session.</summary>
    public Action? OpenManager { get; init; }

    /// <summary>The manager page's box (task 6c4c067f): the text and the task page it was opened from; a refusal keeps the text.</summary>
    public Func<string, Guid?, Result>? SendToManager { get; init; }

    /// <summary>The manager page's Claude button (task 6c4c067f, d04cf9f0).</summary>
    public Action? OpenManagerTerminal { get; init; }

    /// <summary>The user's messages the manager's page draws as their bubbles (ManagerRecord.Messages), oldest first.</summary>
    public Func<IReadOnlyList<ManagerMessage>>? ManagerMessages { get; init; }

    /// <summary>The stop menu's "Stop Claude and close" (task 37cd7081): TasksBoard.Close with stopClaude.</summary>
    public Func<Guid, Result>? StopClaudeAndClose { get; init; }

    /// <summary>The "Close anyway" menu's item (task 579f2e4c): TasksBoard.Close with anyway.</summary>
    public Func<Guid, Result>? CloseAnyway { get; init; }

    /// <summary>A session's Open in the thread (Task 9): the task's id and the session's. None, no Open buttons.</summary>
    public Action<Guid, string>? OpenSession { get; init; }

    /// <summary>A session line's Compact (task 3cd6deba): the task's id and the session's. None, no Compact buttons.</summary>
    public Action<Guid, string>? CompactSession { get; init; }

    /// <summary>A session line's Clear (task 3cd6deba): the task's id and the session's. None, no Clear buttons.</summary>
    public Action<Guid, string>? ClearSession { get; init; }

    /// <summary>
    /// A session line's Phone (Deskbar task c1c2d155): Remote Control turned on in that session, to carry on from the Claude
    /// app; the task's id and the session's. None, no Phone buttons.
    /// </summary>
    public Action<Guid, string>? RemoteControlSession { get; init; }

    /// <summary>
    /// A session line's End, and the "⋯" menus' "End all sessions (N)" (Deskbar-reports #32, ClaudeTaskActions.EndSessions):
    /// the task's id and the session's id, or None for every session End all sessions ends. Asked after the user's yes.
    /// None, no End buttons and no item.
    /// </summary>
    public Action<Guid, Maybe<string>>? EndSessions { get; init; }

    /// <summary>
    /// The "⋯" menus' "Restart on" submenu (server-first placement PR 3b): the machines the task's latest session can move to
    /// now (connected servers that take a moved session, and This PC for a hosted one), asked when the menu opens. None, or
    /// an empty list, no submenu.
    /// </summary>
    public Func<Guid, IReadOnlyList<MoveTarget>>? RestartTargets { get; init; }

    /// <summary>"Restart on" a machine: the task's id and the target's word ("here" or the machine name). None, no submenu.</summary>
    public Action<Guid, string>? RestartOn { get; init; }

    /// <summary>The manager page's Compact (task 3cd6deba). None, no Compact button on the page.</summary>
    public Action? CompactManager { get; init; }

    /// <summary>The manager page's Clear (task 3cd6deba). None, no Clear button on the page.</summary>
    public Action? ClearManager { get; init; }

    /// <summary>The manager page's Inspect (task 9a61011a). None, no Inspect button on the page.</summary>
    public Action? InspectManager { get; init; }

    /// <summary>
    /// Whether the manager's docked panel makes room for itself (task 4c4a78ce, AppState.ManagerDockMakesRoom): the docked
    /// page's "Make room" box. None, no box.
    /// </summary>
    public Func<bool>? ManagerMakesRoom { get; init; }

    /// <summary>The docked page's "Make room" box ticked (true) or unticked (TasksBoard.SetManagerMakesRoom). None, no box.</summary>
    public Action<bool>? SetManagerMakesRoom { get; init; }

    /// <summary>The docked page's Undock button (TasksBoard.UndockAssistant, Deskbar task 1aae707f). None, no button.</summary>
    public Action? UndockManager { get; init; }

    /// <summary>Whether the docked page has an assistant to undock. None or false, no Undock button.</summary>
    public Func<bool>? CanUndockManager { get; init; }

    /// <summary>An undocked page's Dock button (TasksBoard.DockAssistant). None, no button.</summary>
    public Action? DockManager { get; init; }

    /// <summary>The id an assistant's page finds its Run here runs under (PageRuns): its project's. None, ManagerSession.PageId.</summary>
    public Func<Guid>? ManagerRunsPage { get; init; }

    /// <summary>
    /// The transcript a task's Inbox page follows for Claude's messages and steps (ClaudeChatSource.Choose over the task's
    /// sessions). Called on the UI thread; cheap (a remembered path and the thread's own session states). None, the page
    /// shows its thread as before.
    /// </summary>
    public Func<Guid, ChatSource>? TranscriptOf { get; init; }

    /// <summary>
    /// "Add subtask…" on a line (subtasks spec, Petre's pick A): the task a subtask added from that line goes under, the
    /// line's own or its parent for a subtask's line (TaskBoard.SubtaskParentFor), or null for an unknown line. None, the
    /// menu has no "Add subtask…".
    /// </summary>
    public Func<Guid, SubtaskParentView?>? SubtaskParent { get; init; }

    /// <summary>
    /// The box in a thread (task 0eb943d8): adds a subtask under the line's task (or its parent, for a subtask's line) with
    /// that title and, when given, that description (pictures included), then opens it where the thread was
    /// (TasksBoard.AddSubtaskInThread); whether it worked.
    /// </summary>
    /// <remarks>The last flag says the box was in a subtask's thread drawn inside its parent's open thread (task 249a1e8a),
    /// where the new sibling opens in place as well.</remarks>
    public Func<Guid, string, Func<Guid, Result<string>>?, bool, bool>? AddSubtaskHere { get; init; }

    /// <summary>
    /// Shows one task: picked, its thread open, scrolled into view, past any filter that hides it
    /// (TasksBoard.ShowTask). A subtask in a thread and the task window's "Show in the tasks panel" use it.
    /// </summary>
    public Action<Guid>? ShowTask { get; init; }

    /// <summary>Puts a task under another, or (none) makes it a plain task again (TaskService.SetParent); whether it worked.</summary>
    public Func<Guid, Maybe<Guid>, bool>? SetParent { get; init; }

    /// <summary>
    /// Drag to nest: the tasks a dragged task could be dropped into as their subtask (TaskBoard.ParentCandidates, every
    /// one, not the menu's first fifteen). None, a drag only reorders.
    /// </summary>
    public Func<Guid, IReadOnlySet<Guid>>? NestTargets { get; init; }

    /// <summary>Snoozes a task for one of the menu's lengths (task 6da8d7eb). None, no snooze button and no menu item.</summary>
    public Action<Guid, SnoozeChoice>? Snooze { get; init; }

    /// <summary>"Wake now" on a snoozed task; on a recurring one between runs it runs it.</summary>
    public Action<Guid>? Wake { get; init; }

    /// <summary>
    /// Pins a task to the top of the Inbox (true) or unpins it (task be98c892, TasksBoard.PinOnTop). None, no menu item.
    /// </summary>
    public Action<Guid, bool>? PinOnTop { get; init; }

    /// <summary>
    /// Makes a task a priority task (true) or an ordinary one again (Deskbar task 861bbb5a, TasksBoard.SetPriority). None,
    /// no checkbox and no menu item.
    /// </summary>
    public Action<Guid, bool>? SetPriority { get; init; }

    /// <summary>
    /// Makes a task evergreen (true) or an ordinary one again (Deskbar task 8e5b3ab2, TasksBoard.SetEvergreen). None, no
    /// checkbox and no menu item.
    /// </summary>
    public Action<Guid, bool>? SetEvergreen { get; init; }

    /// <summary>
    /// The "Repeat" submenu (task 0b78269e): a schedule text, Custom…'s words or "off" for a task (TasksBoard.Repeat). None,
    /// the submenu does not show.
    /// </summary>
    public Action<Guid, string>? Repeat { get; init; }

    /// <summary>The "Subtasks" checkbox (task 173ef268): true draws subtasks under their parent, false folds them. None, no checkbox.</summary>
    public Action<bool>? ShowSubtasks { get; init; }

    /// <summary>The "Text" tick beside the search box (task b1db5946): true looks for the words in every text of a task, false in its title only. None, the tick does nothing.</summary>
    public Action<bool>? SearchInText { get; init; }

    /// <summary>The "Closed" tick beside it (Deskbar task 43592bc5): true lets a search find closed tasks too. None, the tick does nothing.</summary>
    public Action<bool>? SearchInClosed { get; init; }

    /// <summary>The Filter sheet's "Waiting for merge" chip (Deskbar task 4d890f8c): true shows only the tasks waiting for a merge, false all. None, no chip.</summary>
    public Action<bool>? FilterWaitingForMerge { get; init; }

    /// <summary>
    /// A click on a paired server's machine chip (Deskbar task 5602b339, TasksBoard.ShowOnServer): only the tasks running
    /// on that server, or every task again when it is the one already shown. None, the chip does not click.
    /// </summary>
    public Action<Guid>? ShowOnServer { get; init; }

    /// <summary>The server filter's chip × (InboxFilter.Host, TasksBoard.ClearServerFilter).</summary>
    public Action? ClearServerFilter { get; init; }

    /// <summary>A machine chip in the Inbox's workspace row (Deskbar task 5602b339, TasksBoard.FilterMachine). None, no chips.</summary>
    public Action<Machine>? FilterMachine { get; init; }

    /// <summary>A person's chip in the Inbox's header, by GitHub login (Deskbar task 8de0db06, TasksBoard.FilterPerson).</summary>
    public Action<string>? FilterPerson { get; init; }

    /// <summary>The person filter's chip × (InboxFilter.Person, TasksBoard.ClearPersonFilter).</summary>
    public Action? ClearPersonFilter { get; init; }

    /// <summary>A paired server's machine name by its id, "the server" while unknown (TasksBoard.MachineName), for a page's session chips.</summary>
    public Func<Guid, string>? MachineName { get; init; }

    /// <summary>The Inbox's "By workspace" checkbox (task 522f234d): true groups each section by workspace under "Everywhere", false keeps the List's order. None, no checkbox.</summary>
    public Action<bool>? GroupByWorkspace { get; init; }

    /// <summary>A workspace caption's click in the Inbox (task 3bec9b6d): the run's fold key, then true to fold it, false to show its lines. None, captions do not fold.</summary>
    public Action<Guid, bool>? FoldWorkspace { get; init; }

    /// <summary>Step 2 of the project assistant design: the name the manager page shows, the shown assistant's ("Gepha assistant").</summary>
    public Func<string?>? ManagerName { get; init; }

    /// <summary>Step 2 of the project assistant design: a project line's Assistant action, by the project's id.</summary>
    public Action<Guid>? OpenAssistant { get; init; }

    /// <summary>Step 2: a project line's "What else do I need to do here", by the project's id.</summary>
    public Action<Guid>? AskAssistant { get; init; }

    /// <summary>Deskbar task e9aff00f: a project line's Merge loop, by the project's id (App.MergeLoop).</summary>
    public Action<Guid>? MergeLoop { get; init; }

    /// <summary>Deskbar task e9aff00f: Run here on the assistant's page; its reply goes to the assistant shown (App.RunOnAssistant).</summary>
    public Action<CommandToRun>? RunOnAssistant { get; init; }

    /// <summary>Deskbar task d1e06aa0: a project line's Close finished, the project and the tasks it closes (TasksBoard.CloseFinished).</summary>
    public Action<Guid, IReadOnlyList<Guid>>? CloseFinished { get; init; }

    /// <summary>Deskbar task d1e06aa0: the Undo beside it, by the project's id (TasksBoard.UndoClosing).</summary>
    public Action<Guid>? UndoClosing { get; init; }

    /// <summary>Deskbar task c6dc34b6: a project line's Snooze menu, the project and the length (TasksBoard.SnoozeProject).</summary>
    public Action<Guid, SnoozeChoice>? SnoozeProject { get; init; }

    /// <summary>Deskbar task c6dc34b6: the menu's "Every weekend" switch (TasksBoard.SetProjectWeekends).</summary>
    public Action<Guid, bool>? SetProjectWeekends { get; init; }

    /// <summary>Deskbar task c6dc34b6: the menu's and the quiet line's Wake now (TasksBoard.WakeProject).</summary>
    public Action<Guid>? WakeProject { get; init; }

    /// <summary>The Inbox's "Open in windows" checkbox (task 2d8215a1): true opens tasks in windows of their own, false as pages in the panel. None, no checkbox.</summary>
    public Action<bool>? OpenTasksInWindows { get; init; }

    /// <summary>The Inbox's "Claude lines on the bar" checkbox (task a0dabf4c): true draws Claude's tasks as lines on the bar, false counts them in its kind buttons. None, no checkbox.</summary>
    public Action<bool>? ClaudeLinesOnBar { get; init; }

    /// <summary>
    /// "Open in window" (task dca4ebeb): the task in a window of its own (TasksBoard.OpenWindow). None, the item and the
    /// thread's button do not show.
    /// </summary>
    public Action<Guid>? OpenWindow { get; init; }

    /// <summary>
    /// "Open in a new workspace" (Deskbar task fdbc8832): the task's page in a new throwaway workspace right below the one
    /// in front (TasksBoard.OpenInNewWorkspace). None, the menu item and the buttons do not show.
    /// </summary>
    public Action<Guid>? OpenInNewWorkspace { get; init; }

    /// <summary>
    /// "Own workspace" (Deskbar task 683b662c): the task's windows gathered in a workspace of its own below its workspace
    /// (TasksBoard.MakeOwnWorkspace). None, the menu item does not show.
    /// </summary>
    public Action<Guid>? MakeOwnWorkspace { get; init; }
    /// <summary>The toolbar's Stats switch (task 521d2b07): the Stats view in place of the List or the Matrix (TasksBoard.ShowStats).</summary>
    public Action? ShowStats { get; init; }

    /// <summary>A task's line in the Stats view: leave Stats and show that task (TasksBoard.OpenFromStats).</summary>
    public Action<Guid>? OpenFromStats { get; init; }

    /// <summary>
    /// A subtask's way to its parent, given the parent's id (task 54b39c4c): the "Subtask of" link in its thread and
    /// "Open parent" in its line's menu (TasksBoard.OpenParent). None, neither shows.
    /// </summary>
    public Action<Guid>? OpenParent { get; init; }

    /// <summary>
    /// A click on a link in a task's text (its question or status line, description, comments, pull requests), given the
    /// task's id and the address (task 26f15d70): TasksBoard.OpenLink, which goes to the task's workspace first so the
    /// page opens there. None (a window built without a controller), the link opens on the desktop in front, as before.
    /// </summary>
    public Action<Guid, Uri>? OpenLink { get; init; }

    /// <summary>
    /// The hover button on a web link in a task's text (Deskbar task 05724df6): the link in a new workspace of its own,
    /// with the window the link was read in beside it. Given the task's id, the address and the handle of the window the
    /// link sits in. None (a window built without a controller), links have no such button.
    /// </summary>
    public Action<Guid, Uri, nint>? OpenLinkInNewWorkspace { get; init; }

    /// <summary>
    /// A command's Run button in a task's text (Deskbar task 5b367f87, TasksBoard.RunCommand): given the task's id and the
    /// command, runs it in a new terminal and sends its output back as a reply when it ends. None, commands have no button.
    /// </summary>
    public Action<Guid, CommandToRun>? RunCommand { get; init; }

    /// <summary>The Run button's hover text for a command on a task: the shell, the folder, and where the output goes. None, a plain one.</summary>
    public Func<Guid, CommandToRun, string>? DescribeRun { get; init; }

    /// <summary>
    /// The board's lookup for a task named by its id in a task's text (task 1789d0e3, TaskMentions): the one task an
    /// eight-character id or a whole id names, or None. The markdown makes each such id a link that opens the task in
    /// its window (through OpenLink). None (a window built without a controller), ids stay plain text.
    /// </summary>
    public Func<string, Maybe<TaskItem>>? TaskOf { get; init; }

    /// <summary>
    /// The header's divider drag end (task 3df2d28f): the full line's new column widths, saved with the panel. None, the
    /// dividers still resize the lines on show but nothing is kept.
    /// </summary>
    public Action<TaskColumnWidths>? ResizeColumns { get; init; }

    /// <summary>
    /// The List's Cost and Age header clicks and the Inbox's Sort menu (task b6afd4f1): the sort to use, saved with the
    /// panel (TasksBoard.SortBy). None, the headers and the button do nothing.
    /// </summary>
    public Action<TaskSort>? SortBy { get; init; }

    /// <summary>
    /// Task links: the tasks the picker offers for a task and the typed words, for a duplicate (true) or a related link
    /// (TaskBoard.LinkCandidates, the first few). None, the menu has no "Duplicate of…" or "Related to…".
    /// </summary>
    public Func<Guid, string, bool, IReadOnlyList<TaskLinkView>>? LinkCandidates { get; init; }

    /// <summary>Closes the first task as a duplicate of the second (TaskService.MarkDuplicate); whether it worked.</summary>
    public Func<Guid, Guid, bool>? MarkDuplicate { get; init; }

    /// <summary>Links two tasks as related (TaskService.Relate); whether it worked.</summary>
    public Func<Guid, Guid, bool>? Relate { get; init; }

    /// <summary>Removes the related link between two tasks, a related line's cross.</summary>
    public Action<Guid, Guid>? Unrelate { get; init; }

    /// <summary>Records that the second task's work fixes the first (TaskService.MarkFixedBy, Deskbar task 29187cc1); whether it worked.</summary>
    public Func<Guid, Guid, bool>? MarkFixedBy { get; init; }

    /// <summary>Removes a task's fixed-by link (TaskService.UnmarkFixedBy), the fixed-by line's cross.</summary>
    public Action<Guid>? UnmarkFixedBy { get; init; }

    /// <summary>
    /// "Mark deployed" on a line whose change is merged in another repository but not reported running (task 8470d176,
    /// phase 2; TaskRowView.CanMarkDeployed): TaskService.MarkDeployed with TaskService.MarkedByHand. None, no item.
    /// </summary>
    public Action<Guid>? MarkDeployed { get; init; }

    /// <summary>
    /// The Stop button (task e58a63c4; TasksWindow.StopClaudeText): ends the turn Claude is on for the task and leaves its
    /// session idle (ClaudeTaskActions.StopTurn). None, no Stop button.
    /// </summary>
    public Action<Guid>? StopClaude { get; init; }

    /// <summary>
    /// "Close when finished" and its "Keep open" (Deskbar task 4283d685; TasksWindow.FinishInBox): sets or clears the mark
    /// (TaskService.SetCloseWhenFinished), with whether a turn of the task runs now, so a press with none running closes at
    /// once. Whether it took. None, no button.
    /// </summary>
    public Func<Guid, bool, bool>? CloseWhenFinished { get; init; }

    /// <summary>
    /// The mode line under a task page's comment box (task 423db406): what it shows of the running session the page follows,
    /// given the task, the session and the mode the page's transcript last named; null for no line. Null in the tests.
    /// </summary>
    public Func<Guid, string, Maybe<SessionMode>, SessionModeView?>? SessionModeOf { get; init; }

    /// <summary>The mode line's menu: switch the task's session to this mode (task 423db406). Null: the line opens no menu.</summary>
    public Action<Guid, string, SessionMode>? SwitchMode { get; init; }

    /// <summary>
    /// The model's pill under a task page's comment box (task 86347515): what it shows of the session the page follows, given
    /// the task, the session and the model the page's transcript last named; null for no pill. Null in the tests.
    /// </summary>
    public Func<Guid, string, Maybe<string>, SessionModelView?>? SessionModelOf { get; init; }

    /// <summary>The model menu: put the task's session on this model (task 86347515). Null: the pill opens no menu.</summary>
    public Action<Guid, string, ModelChoice>? SwitchModel { get; init; }

    /// <summary>
    /// Posts a comment with "Stop Claude's turn and send now" ticked (task 060f6502): the task's working background
    /// session stops its turn and is resumed with the comment and whatever it had not read yet. Whether it was posted.
    /// None, no tick box under the comment box.
    /// </summary>
    public Func<Guid, string, bool>? CommentStoppingTurn { get; init; }

    /// <summary>
    /// "Stop and send" beside his comment marked "sent, not read yet" (Deskbar task 7db38826, TaskService.StopAndSend), by the
    /// comment's id: the task's session stops its turn and reads its waiting messages now. None, no such link.
    /// </summary>
    public Action<Guid>? StopAndSend { get; init; }

    /// <summary>
    /// The comment box's Stop and send pressed with nothing typed (Deskbar task 7db38826, TaskService.StopAndSendWaiting), by
    /// the task's id: the same stop for whatever of his still waits. Whether it was asked for. None, the press does nothing.
    /// </summary>
    public Func<Guid, bool>? StopAndSendWaiting { get; init; }

    /// <summary>
    /// "Start anyway" on a line's menu (task baf83d68): ClaudeTaskActions.StartAnyway, the twin of `task start <id>
    /// --anyway`. None, no item.
    /// </summary>
    public Action<Guid>? StartAnyway { get; init; }

    /// <summary>
    /// "Hold" on a line's menu (task baf83d68): ClaudeTaskActions.Hold, the twin of `task hold <id>`. None, no item.
    /// </summary>
    public Action<Guid>? Hold { get; init; }

    /// <summary>
    /// "Hold until the limits are back" on a line's menu (task baf83d68): ClaudeTaskActions.Hold with untilLimits, the twin
    /// of `task hold <id> --until-limits`. None, no item.
    /// </summary>
    public Action<Guid>? HoldUntilLimits { get; init; }

    /// <summary>
    /// "Reevaluate", the icon after a Claude task's Claude icon (task 3dd07539): TaskService.Reevaluate, which asks the task's
    /// Claude session to check where the task stands and fix it. None, no button and no item.
    /// </summary>
    public Action<Guid>? Reevaluate { get; init; }

    /// <summary>
    /// The arrow keys' selection (TasksBoard.Select, task b61f79de): the task selected and scrolled into view, its thread
    /// left as it is. None (a bare window in a test), the arrows select nothing.
    /// </summary>
    public Action<Guid>? Select { get; init; }
}

/// <summary>
/// What a task window draws (task dca4ebeb): the task's line with its thread open, the workspaces for its "Move to…"
/// menu (WorkspaceChipMenu's entries) and the time "now" is, for the task's age.
/// </summary>
internal sealed partial record TaskDetailView(TaskRowView Row, IReadOnlyList<WorkspaceChipMenu.Entry> Places, DateTimeOffset Now);

/// <summary>A subtask as its parent's open thread lists it: id, title (first line), status and status line.</summary>
internal sealed record SubtaskView(Guid Id, string Title, TaskStatus Status, string StatusLine)
{
    /// <summary>Whether the subtask is evergreen (Deskbar task 8e5b3ab2): its tick in the thread is held, not a close.</summary>
    public bool Evergreen { get; init; }

    /// <summary>
    /// The subtask's own row (task 249a1e8a), its thread filled in while that thread is open (task 0eb943d8): the parent's
    /// thread draws it as a full line, and its thread in place under that line. Null when the subtask has a line of its
    /// own elsewhere in the view (HasLine), and for a hand-edited file where a task is its own parent.
    /// </summary>
    public TaskRowView? Row { get; init; }

    /// <summary>
    /// Whether the subtask has a line of its own in the view drawn now (a waiting one in the pinned block, a closed one,
    /// any in the Matrix): its entry then goes to that line rather than opening it in place.
    /// </summary>
    public bool HasLine { get; init; }

    /// <summary>Whether the subtask was just closed and can still be undone: its tick in the thread shows Undo.</summary>
    public bool Closing { get; init; }

    /// <summary>The subtask's own quadrant, which a drag of its entry out of the thread drops by (task f64d06ae).</summary>
    public Quadrant Quadrant { get; init; } = Quadrant.IV;

    /// <summary>What its tick in the thread says on hover, as a line's tick would (TaskViews.TickTip).</summary>
    public string TickTip { get; init; } = "";

    /// <summary>
    /// The mark the subtask's own Inbox line wears (task 35bdee23, TasksBoard.InboxMarkOf): the page's subtask shelf draws
    /// it as a small tile in front of each title, so a parent's page says which subtask waits on him, which is working and
    /// which is finished the way the Inbox does. Set only for <see cref="TaskRowView.PageSubtasks"/>; null elsewhere, where
    /// the shelf falls back to the "↳" arrow.
    /// </summary>
    public InboxMark? Mark { get; init; }
}

/// <summary>The parent "Add subtask…" puts a new task under: its id, its title for the chip and its workspace.</summary>
internal sealed record SubtaskParentView(Guid Id, string Title, Maybe<Guid> Workspace);
