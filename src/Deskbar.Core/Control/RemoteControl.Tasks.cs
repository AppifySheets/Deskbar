using System.Globalization;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

using Deskbar.Core.Remote;

namespace Deskbar.Core.Control;

// THE `task` COMMANDS: the pipe twins of what Petre does to tasks in the bar and the window, for a script or a
// session acting for him. Design: docs/superpowers/specs/2026-11-22-tasks-board-design.md ("Left to the builder":
// the pipe commands, and `task list` stays JSON).
//
//   task list [--closed|--waiting] [--brief]   (--brief: one plain line per task, for a duplicate check)
//   task merge-commands [--repo <owner/name>]  (the user's merge-commands skill: what waits on his merge, MergeCommands)
//   task overview                     (one line per open task, for the manager session: TaskOverview)
//   task show <id> [--all]            (one task as `list` prints it, thread text included; --all: every past session
//                                      and status change, which the other forms cut to the latest)
//   task add <title>|- [--workspace <name>|none] [--important] [--urgent] [--parent <id>] [--sort-out] [--session <sid>]
//   task close <id> [--stop-claude|--anyway]
//   task health [<id>]                (why a session cannot be reached, Deskbar-reports #37; RemoteControl.Health.cs)
//   task end-sessions <id> [<session>]  (End and End all sessions, Deskbar-reports #32)
//   task restart <id> --on <machine|here>  (server-first placement PR 3b: "Restart on", the session moves with its transcript)
//   task reopen <id>
//   task status <id> <backlog|in-progress|waiting|done|others>
//   task rename <id> <title>
//   task move <id> <workspace>|none
//   task comment <id> <markdown>
//   task delete <id>
//   task flag <id> important|urgent on|off
//   task order <id> top|end|<n>
//   task assign <id> me|claude
//   task pr <id> <url>                       (task e7aa49b1: a pull request on the task, found by its number in search)
//   task pr <id> <url> --deploy              (task 1565789d: the task's deploy pull request, watched for its merge)
//   task pr <id> <url> --remove              (Deskbar-reports #59: a pull request taken off the task, from either list)
//   task describe <id> <markdown>|-          (Ruling 58: his own description under the title)
//   task comment-edit <comment-id> <markdown>|-   (his own comment only; a session's is refused)
//   task goal <id> <goal-id>|none     (the goals planner; needs the goal service, RemoteControl.Goals.cs)
//   task snooze <id> 1h|3h|tomorrow|monday|<n>m|<n>h|<n>d   (task 6da8d7eb: the tasks panel's snooze menu, TaskSnooze)
//   task wake <id>                    (its "Wake now")
//   task pin <id>                     (task be98c892: the line menu's "Pin to top", the task atop every Inbox tab)
//   task unpin <id>                   (its "Unpin")
//   task duplicate <id> <of-id>       (task links: close <id> as a duplicate of <of-id>)
//   task relate <id> <other-id>       (task links: related, read both ways)
//   task unrelate <id> <other-id>
//   task go <id>
//   task open <id>                    (task dca4ebeb: the task in a window of its own, the menus' "Open in window")
//   task open <id> --new-workspace    (task fdbc8832: the same in a new throwaway workspace, "Open in a new workspace")
//   task own-workspace <id>           (task 683b662c: the task's own workspace, its windows moved in, "Own workspace")
//   task link <id>                    (task 5016d533: a markdown link that opens the task in Deskbar, "Copy link")
//   task start <id> [--folder <path>] [--model <model>]
//   task sort-out <id>                (the line menu's "Sort it out (again)": the sort-out session on a free task, TaskSortOut)
//   task open-session <id> <session>
//   task repeat <id> <schedule>|off [--model <model>] [--folder <path>]   (recurring tasks, task 0b78269e; TaskRepeatReply)
//
// `go`, `start` and `open-session` (Task 9 of docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md,
// "Where the clicks are") are the twins of a line's double-click, "Start Claude on this" and the thread's Open. They
// act through TaskSessionCommands, which the app hands in, since windows, terminals and `claude` are its business; the
// pipe only finds the task (and the session) and, for `start`, the folder. A script cannot answer a pick list, so
// `start` without --folder starts only where exactly one folder is known and otherwise refuses, naming the
// candidates; nor does it ask before a second session on a task, since a script asking for one means it. `start`
// answers once the session is on its way: `claude --bg` is waited for off the UI thread, and its failure (an
// untrusted folder) lands in the task's thread, where the session's own words are.
//
// `start` is the menu item's twin in what it starts, NOT in the window: it opens none (task 43833985). Nobody clicked
// in Deskbar for it. The callers are other Claude sessions handing work on (a sweep starting the rounds it filed) and
// the manager, and a terminal attached to the new session landed on Petre's screen in the middle of his own work
// ("this started when it should have started in the background"). So it goes through StartQuietly, as a session's
// `task subtask` does: the session runs in the background, shows in the tasks panel's Claude block, and Open Claude
// on its line (or `task open-session`) attaches a window when he wants one.
//
// `flag` and `order` (Task 12, Rulings 25 and 28) are the twins of the toggles on a line and of dragging it. The flags
// name Covey's quadrant (TaskOrder.cs); a flag that changes the quadrant puts the task on top of its new one, as the
// toggle does. `order` moves a task within its own quadrant, n counting from 1 and clamped to the quadrant's length
// (a drag across quadrants is a flag change plus an order, so a script does it in two steps). A task waiting on you
// or Done is pinned above the quadrants until answered or closed (task eefb986a pinned Done), so `order` moves it
// within its part of the pinned block instead, as a drag does (TaskBoard.Place says so; task f41d7857). `list` prints each task's flags, its quadrant ("I" to "IV") and its 1-based `order` in
// it, null while it is pinned.
//
// The timer build's `task timer` and `task add --in` are gone with the timers. The forms a Claude session uses for
// its own task (join, new, status-line, ask, done, comment, later), each with `--session <id>`, are in
// RemoteControl.ClaudeHook.cs with the hooks that tell a session about them.
//
// Every verb calls the same TaskService method the UI calls, so a task changed from a script obeys the rules a
// click does and the bar redraws from the service's Changed. An id is the task's Guid or any unique prefix of at
// least four characters (TaskBoard.Find); `list` prints them in full. A comment from here is Petre's (no session).
//
// STATUS NAMES on the pipe are lowercase with hyphens: backlog, in-progress, waiting, done, closed. `waiting` is
// Waiting on you, shortened because it is the one a script types. `status` takes the first four; closed is refused
// with a pointer at `close`, the one way to close (TaskBoard.SetStatus).
//
// `task` is in ControlArguments.AboutTheCaller, so the client appends `--from <folder>` to every call. It is
// stripped first. Only `add` uses it: without --workspace the note goes on the workspace of the caller's editor
// window (CallerOf, shared with `open` and `attention`), else on the workspace of the latest task worked on in the
// caller's repo (SessionWorkspace, task f905b1a7). A caller with neither and no --workspace is refused,
// because a note on the wrong workspace is worse than one that was not written.
//
// Every failure is one line and changes nothing: parsing and lookups finish before the first service call.
public sealed partial class RemoteControl
{
    const string NoWorkspaceForTask = "Not run from a workspace's folder; pass --workspace <name> or --workspace none";

    // The pipe's name for each status, both ways (see the header).
    static readonly IReadOnlyList<(TaskStatus Status, string Name)> StatusNames =
    [
        (TaskStatus.Backlog, "backlog"),
        (TaskStatus.InProgress, "in-progress"),
        (TaskStatus.WaitingOnYou, "waiting"),
        (TaskStatus.Done, "done"),
        (TaskStatus.Closed, "closed"),
        // Deskbar-reports #137: `task status <id> others` sets it by hand, under the same rule as `task waiting`.
        (TaskStatus.WaitingOnOthers, "others"),
    ];

    // The `task` commands that only read and have no form of their own for a session. Plain `task family` is left out: with
    // --session it is the session's form, its own task's family, while `task family <id>` names its task like the rest.
    static bool ReadsOnly(string[] args) => args is
        ["show" or "link" or "list" or "overview" or "stats" or "cost" or "costs" or "merge-commands" or "health", ..]
        or ["family", _] or ["red-main", "holds", ..];

    ControlReply Task(string[] rest)
    {
        if (tasks is not { } service) return ControlReply.Fail("Tasks are not available");
        var (words, from) = SplitFrom(rest);
        // A session's own forms carry --session (RemoteControl.ClaudeHook.cs); everything below is the user's or a
        // script's. `task comment` is both: with --session it comments on the session's own task, without it on an id.
        var (args, session) = SplitSession(words);
        // The manager session (docs/superpowers/specs/2026-11-25-manager-session-design.md) is the session started in its
        // own folder, told by `--from`. An empty manager folder (no manager in this copy) matches nothing. It coordinates
        // and never finishes a task: delete, close past its guards and the done/closed statuses are refused before anything
        // is looked up. A plain `close <id>` of a task that is already Done is the one close it may make (task a2e7022d,
        // ManagerSession.CloseNotDoneRefusal); that needs the task, so it is checked in its own arm below.
        var byManager = ManagerSession.IsManager(Folder(from), taskSessions?.ManagerFolder ?? "", LongPath);
        // A project's assistant (step 2 of the project assistant design) is a caller in a folder under the manager folder,
        // so byManager holds for it and every refusal below applies; which project it speaks for is its folder's
        // (AssistantOf). None for the single manager in the root, which keeps the old record and the whole board.
        var assistant = byManager ? AssistantOf(Folder(from)) : Maybe<Guid>.None;
        if (byManager && OrphanedAssistant(Folder(from))) return ControlReply.Fail(OrphanedRefusal);
        // Who a status change this request makes is by (Deskbar task 7cbffc3d, TaskService.Because): a session's own form
        // names that session, the manager's folder the manager, and anything else by id is "a command", since the pipe
        // cannot tell the user at a terminal from a script or a session acting on another task. Until the reply is built.
        using var cause = service.Because(session is { } named && !string.IsNullOrWhiteSpace(named) && !byManager
            ? new StatusCause(StatusActor.Claude) { Session = named.Trim() }
            : new StatusCause(byManager ? StatusActor.Manager : StatusActor.Command));
        if (byManager && FinishesATask(args)) return ControlReply.Fail(ManagerSession.Refusal);
        // Nor does it touch a comment's text or fold one away (final review, item 1): comment-edit would rewrite the
        // user's own words as the user's edit, and comment-settle is checked here, before the session forms' refusal
        // below, so it gets this answer with or without its --session.
        if (byManager && TouchesAComment(args)) return ControlReply.Fail(ManagerSession.CommentRefusal);
        // The manager has no task of its own, so every session form (--session) is refused from its folder: `done` would
        // finish a task, and join, ask, answered, comment --session and the rest would answer another session's question
        // or speak as that session. Its own ids come from `task show`, so it can name any session.
        if (byManager && session is not null) return ControlReply.Fail(args is ["done"] ? ManagerSession.Refusal : ManagerSession.JoinRefusal);
        // The reserved author ids (TaskComment.IsReservedAuthor) are refused before anything is looked up or stored: no real
        // session has one, and a session form under one would join a task as "manager" or "deskbar" and then comment, ask
        // or settle under that name, so its lines would show as the manager's or Deskbar's own (task 942ed8f3).
        // A session this PC runs for a task on the paired PC never gets here: Execute carries its commands there first
        // (HostedCommand, remote sessions step 4).
        // `task restart` names its task by id, so a --session along with it (sessions add it to every command out of
        // habit, and a session moving itself runs it, Deskbar task baf4e710) only says who asked: the by-id form runs.
        // Who asked is still read by the restart, though: its own session gets the after-turn form (Deskbar-reports #108).
        var restartCaller = args is ["restart", ..] ? (string.IsNullOrWhiteSpace(session) ? caller : session.Trim()) : null;
        // `task snooze <id> <length>` and `task wake <id>` name their task by id the same way (Deskbar task 8514ef26, report
        // #120): with a --session added they used to fall to the session forms, which have no snooze, and printed every
        // task usage line while snoozing nothing.
        if (session is not null && args is ["restart", ..] or ["snooze", _, _] or ["wake", _] && !byManager) session = null;
        // The commands that only read are the same for every caller, so a --session along with them is set aside too
        // (Deskbar-reports #191: the memory investigator, told to pass --session to every task command, had `task show`
        // refused with every usage line). The manager's --session was refused above, for these as for the rest.
        if (session is not null && ReadsOnly(args)) session = null;
        if (session is not null)
            return string.IsNullOrWhiteSpace(session)
                ? ControlReply.Fail("--session needs the session's id")
                : TaskComment.IsReservedAuthor(session.Trim())
                    ? ControlReply.Fail($"--session {session.Trim()} is a name Deskbar keeps for its own lines, not a session's id. Pass your own session id, the one your briefing gives.")
                    : SessionTask(service, args, session.Trim(), from);
        // `task start <id> ... --on <where>` (server-first placement PR 3, TaskItem.StartOn): the pin is stored first, then
        // the start goes as it would without --on, so every other form of `task start` takes it too. A start refused after
        // that (a closed task, a hold) leaves the pin: it says where the task's next session goes, whenever that is.
        if (args is ["start", var pinned, .. var startWords] && startWords.Contains(StartOnFlag, StringComparer.OrdinalIgnoreCase))
        {
            var pin = StartOnPin(startWords);
            if (pin.IsFailure) return ControlReply.Fail(pin.Error);
            var set = service.Board.Find(pinned).Bind(task => service.SetStartOn(task.Id, pin.Value.On));
            if (set.IsFailure) return ControlReply.Fail(set.Error);
            args = ["start", pinned, .. pin.Value.Others];
        }
        return args switch
        {
            // The manager's own question (task 61e4d143, ManagerQuestion): `task ask -` from its folder, with no --session
            // because it has no task, stores one question on the manager's record for the manager line at the top of
            // "Waiting on you"; `task answered` clears it. Checked before the session-form refusal below, which every
            // other caller without --session still gets.
            // The manager's ask is a question of its own, never a deploy hand-over (task a87891ca): it has no task to hand over.
            ["ask", _, "--deploy"] or ["ask", "--deploy", _] when byManager => ControlReply.Fail("The manager's task ask takes no --deploy: a deploy hand-over is a session's, on its own task"),
            // `task ask --again` (task bcbd8533) puts back a task's set-aside question; the manager has no task, so the
            // flag would otherwise become its question's text.
            ["ask", "--again", ..] or ["ask", _, "--again"] when byManager => ControlReply.Fail("The manager's task ask takes no --again: it puts back a session's set-aside question, on its own task"),
            // `--task <id>` (task 189617bf): the question sends the user to that task, so their answer there clears it
            // (ManagerQuestion.SettledOnTask). Either order, as --deploy takes for a session's ask.
            ["ask", var question, "--task", var about] when byManager => ManagerAskedAbout(service, assistant, question, about),
            ["ask", "--task", var about, var question] when byManager => ManagerAskedAbout(service, assistant, question, about),
            ["ask", var question] when byManager => ManagerAsked(assistant, ManagerQuestion.Ask(Maybe.From(ManagerRecordOf(assistant)), question, service.Now)),
            ["answered"] when byManager => ManagerAsked(assistant, ManagerQuestion.Answered(Maybe.From(ManagerRecordOf(assistant)))),
            // `task deployed <x> --unknown` without --session is either the session's form or the by-id form with the
            // reason forgotten (task 485ba96b, review finding), so the refusal names both rather than only the session's.
            ["deployed", _, "--unknown"] or ["deployed", "--unknown", _] => ControlReply.Fail(
                "task deployed <reason> --unknown is a session's form and needs --session <id>; for a task by its id it is task deployed <id> <reason>|- --unknown"),
            // A session's form typed without its --session: it cannot know whose task is meant.
            ["done"] or ["waiting", _] or ["answered"] or ["join", _] or ["new", _] or ["status-line", _] or ["ask", _] or ["ask", _, "--deploy"] or ["ask", "--deploy", _] or ["later", ..] or ["subtask", ..] or ["pr", _] or ["pr", _, "--deploy"] or ["pr", _, "--remove"]
                or ["issue", _] or ["issue", _, "--filed"] or ["duplicate-of", _] or ["relate", _] or ["unrelate", _] or ["deployed", _]
                or ["fixes", _] or ["fixed-by", _] or ["red-main", "take", ..] or ["red-main", "share", ..]
                or ["batch"] or ["batch", "--off"]
                // The sort-out session's hand-off (SessionHandOff) is only ever a session's: it hands off the session's task.
                or ["hand-off", ..] =>
                ControlReply.Fail($"task {args[0]} is a session's form and needs --session <id>"),
            // In the bar's order, the Done tasks' full discs before their hollow rings (task a1debf34, TaskBoard.Pinned).
            ["list"] => Success(service.Board.Pile(t => service.DeliveryOf(t).Shipping).Select(t => Listed(t)).ToArray()),
            // The closed tasks, which every other view leaves out, so one closed by mistake can be found and reopened.
            // The latest closed first: closing stamps UpdatedAt, and nothing but Petre's own edits moves it after that.
            ["list", "--closed"] => Success(service.Board.Tasks.Where(t => t.Status == TaskStatus.Closed)
                .OrderByDescending(t => t.UpdatedAt).Select(t => Listed(t)).ToArray()),
            // THE BRIEF FORMS (Deskbar task 09d9e800): one short line per task, for the look a session takes through the
            // list before it starts (SessionBriefing, "Before you start"). The full list carries every task's whole thread
            // and status log, several MB on a long-used board: too big for the link a session on another PC talks over
            // (HostedCallFallback.Fitted), and far more than a duplicate check needs. The closed ones are the latest
            // BriefClosed, which reaches back weeks; `task show <id>` gives any one task in full.
            ["list", "--brief"] => new ControlReply(ControlReply.Ok,
                BriefLines(service.Board.Pile(t => service.DeliveryOf(t).Shipping))),
            ["list", "--closed", "--brief"] or ["list", "--brief", "--closed"] => new ControlReply(ControlReply.Ok,
                BriefLines(service.Board.Tasks.Where(t => t.Status == TaskStatus.Closed).OrderByDescending(t => t.UpdatedAt).Take(BriefClosed))),
            // The tasks queued to start or resume (task 0a64f87a: the manager started a task, it stayed in the backlog with no
            // session, and nothing said it was queued), in the bar's order, each with its waitsToStart reason.
            ["list", "--waiting"] => Success(service.Board.Pile(t => service.DeliveryOf(t).Shipping)
                .Where(t => WaitsToStart(t).HasValue).Select(t => Listed(t)).ToArray()),
            // The stats view's numbers (task 521d2b07, TaskStats): the burn-up's days with the tasks added and finished on
            // each, the open count at each day's end, and the headline numbers. Days are this machine's local days.
            ["stats"] => TaskStatsReply(service, TaskStats.DefaultDays),
            ["stats", "--days", var days] => int.TryParse(days, out var count) && count is >= 1 and <= 366
                ? TaskStatsReply(service, count)
                : ControlReply.Fail("task stats --days takes a whole number of days from 1 to 366"),
            // What a task's sessions spent (task b0fd7957, TaskCost): one task in full, or every task's totals for analysis.
            ["cost", var id] => service.Board.Find(id).Bind(t => t.Cost.Map(c => (Task: t, Cost: c))
                    .ToResult($"task {t.Id.ToString()[..8]} has no Claude cost recorded: no session's calls were counted for it yet"))
                .Match(found => Success(CostOf(found.Task, found.Cost, withSplit: true)), ControlReply.Fail),
            ["costs"] => Success(Costed(service).Select(found => CostOf(found.Task, found.Cost, withSplit: false)).ToArray()),
            ["costs", "--csv"] => Said(CostsCsv(Costed(service))),
            // What each session spent in the current five-hour limit window, or since a time (task 57d6d241, SpentSince):
            // the question all-time totals cannot answer, "why am I at 64% already?". Sessions on no task count too.
            ["costs", "--window"] => WithSessions(c => SpentReply(service, c.Spent(Maybe<DateTimeOffset>.None))),
            ["costs", "--since", var time] => SpentSinceCosts.ParseSince(time, service.Now, TimeZoneInfo.Local)
                .Match(at => WithSessions(c => SpentReply(service, c.Spent(at))), ControlReply.Fail),
            // The manager session's cheap look at the board (TaskOverview): one line per open task, where `list` is JSON
            // with every thread. `show` is the other half: one task as `list` prints it, thread text included.
            // It opens with the machine's load and the tasks the machine-busy hold keeps back (task 42c36ad7,
            // MachineLoadReport): the manager may run only `task` verbs, so `machine-busy status` is out of its reach.
            // Then, only when there are some, the worktrees kept for Petre to judge (task f3a15645, WorktreeKeptLines).
            // A project's assistant reads its own project only (step 2, TaskProjects.Scope); anyone may read one project with
            // --project <name>, and an assistant may not read another's.
            ["overview"] => Overview(service, assistant.Bind(ProjectById)),
            ["overview", "--project", var name] => assistant.HasValue
                ? ControlReply.Fail("An assistant's task overview is its own project's already; it takes no --project.")
                : TaskProjects.Named(manager.State.Projects, name).Match(project => Overview(service, project),
                    () => ControlReply.Fail($"There is no project named '{name}'. `project list` lists them.")),
            // A flag in the text's place (`project-next --project` with nothing after it) is a mistyped form, not a list.
            ["project-next", var text] when !text.StartsWith("--", StringComparison.Ordinal) => ProjectNextCommand(service, assistant, text, Maybe<string>.None),
            ["project-next", var text, "--project", var name] => ProjectNextCommand(service, assistant, text, name),
            ["project-next", "--project", var name, var text] => ProjectNextCommand(service, assistant, text, name),
            ["show", "--all", var id] => service.Board.Find(id).Match(t => Success(Listed(t, all: true)), ControlReply.Fail),
            ["show", var id, "--all"] => service.Board.Find(id).Match(t => Success(Listed(t, all: true)), ControlReply.Fail),
            ["show", var id] => service.Board.Find(id).Match(t => Success(Listed(t)), ControlReply.Fail),
            // Why a session cannot be reached (Deskbar-reports #37, RemoteControl.Health.cs). Read-only, so the manager may run it.
            ["health"] => WithSessions(c => TaskHealth(service, c, Maybe<string>.None)),
            ["health", var id] when !id.StartsWith("--", StringComparison.Ordinal) => WithSessions(c => TaskHealth(service, c, id)),
            ["health", ..] => ControlReply.Fail("task health takes one task id, or nothing for every open task that needs a look"),
            // Read-only, so the manager and the assistants may run it too. Every open task's merge asks, then one repo's.
            ["merge-commands"] => MergeCommandsReply(service, ""),
            ["merge-commands", "--repo", var repository] => MergeCommandsReply(service, repository),
            ["red-main", "holds", var pull] => RedMainHolds(service, pull, Maybe<string>.None),
            ["red-main", "holds", var pull, "--base", var branch] => RedMainHolds(service, pull, branch),
            ["add", .. var more] => TaskAdd(service, more, from),
            // A task Claude is still working on refuses a plain close (task 37cd7081, TaskBoard.Close), and the refusal
            // names the flag; `--stop-claude` is the menus' "Stop Claude and close", through the app (ClaudeTaskActions).
            // A task that is not finished (task 579f2e4c: it still asks something or has a live session, and its work is not
            // merged) refuses too, and its refusal names `--anyway`, the ticks' "Close anyway".
            // The manager's close (task a2e7022d): only a Done task that does not repeat (ManagerSession.MayClose), with the
            // board's own refusals as they come, never the hints at --anyway and --stop-claude, which it may not run.
            // Its answer is one line (ManagerClosed, task 348947a6), not the whole task as every other change prints.
            ["close", var id] when byManager => ManagerClosed(service, id),
            ["close", var id] => TaskChange(service, id, t => service.Close(t.Id)
                .MapError(e => e == TaskViews.ClaudeStillWorkingRefusal ? $"{e} (task close {id} --stop-claude)"
                    : e == TaskViews.UnfinishedRefusal ? $"{e} (task close {id} --anyway)"
                    : e)),
            ["close", var id, "--stop-claude"] => WithSessions(c => TaskChange(service, id, c.StopAndClose)),
            // The Stop button's twin (task e58a63c4): ends Claude's turn on the task and leaves the session idle, the
            // task open. Refused with the reason when nothing of it is working in the background.
            ["stop-claude", var id] => WithSessions(c => TaskChange(service, id, c.StopTurn)),
            // The mode menu's twin (task 423db406): switches the task's running background session to a permission mode,
            // as Shift+Tab does (ClaudeTaskActions.SwitchModeOf). Refused with the reason the page's line gives.
            ["mode", var id, var mode] => SessionModes.FromName(mode)
                .ToResult($"Unknown mode {mode}: use manual, acceptEdits, plan, auto or bypass")
                .Match(wanted => WithSessions(c => TaskChange(service, id, t => c.SwitchMode(t, wanted))), ControlReply.Fail),
            // The model menu's twin (task 86347515): puts the task's running background session on another model, that session
            // only (ClaudeTaskActions.SwitchModelOf). Families, not versions: the newest of the one named.
            ["model", var id, var model] => SessionModels.FromName(model)
                .ToResult($"Unknown model {model}: use {string.Join(", ", SessionModels.Offered.Select(m => m.Alias))}")
                .Match(wanted => WithSessions(c => TaskChange(service, id, t => c.SwitchModel(t, wanted))), ControlReply.Fail),
            // End and End all sessions' twin (Deskbar-reports #32): more than Stop, the session's Claude process is ended,
            // a windowless one too, and the session is marked ended by the user so nothing wakes it on its own. Every
            // session that may still run, or the one named. The manager may run it; its briefing says only at the user's word.
            ["end-sessions", var id] => WithSessions(c => TaskEndSessions(service, c, id, Maybe<string>.None)),
            ["end-sessions", var id, var sessionId] => WithSessions(c => TaskEndSessions(service, c, id, sessionId)),
            // The "Restart on" menu's twin (server-first placement PR 3b, the app's SessionMover): the task's latest session
            // moves to that machine with its transcript and resumes there, and the task's sessions start there from now on.
            // Refused at once with the reason (unpushed work, a turn under way, a target not connected); otherwise the move's
            // steps and its outcome land in the task's thread, since a transcript upload takes longer than the pipe waits.
            // From the task's own session (Deskbar-reports #108) the plain form is the after-turn one: that session is always
            // in a turn while it runs the command, so the plain move would only refuse it. Anyone else, as before.
            ["restart", var id, "--on", var where] when !byManager && OwnSession(service, id, restartCaller) =>
                WithSessions(c => TaskRestartAfterTurn(service, c, id, where)),
            ["restart", var id, "--on", var where] => WithSessions(c => TaskRestart(service, c, id, where)),
            // A SESSION MOVING ITSELF (Deskbar task baf4e710): a session on a server that finds its task needs this PC runs
            // `task restart <id> --on here --after-turn` and ends its turn. It cannot move while in a turn (the move ends it),
            // so the move waits for the turn to end (the app's SessionMover.RestartAfterTurn). A --session that came along
            // was set aside above, before the session forms.
            ["restart", var id, "--on", var where, "--after-turn"] => WithSessions(c => TaskRestartAfterTurn(service, c, id, where)),
            ["restart", ..] => ControlReply.Fail("task restart needs where: task restart <id> --on <machine|here>"),
            ["close", var id, "--anyway"] => TaskChange(service, id, t => service.Close(t.Id, anyway: true)
                .MapError(e => e == TaskViews.ClaudeStillWorkingRefusal ? $"{e} (task close {id} --stop-claude)" : e)),
            ["reopen", var id] => TaskChange(service, id, t => service.Reopen(t.Id)),
            ["status", var id, var status] => ParseStatus(status)
                .Match(s => TaskChange(service, id, t => service.SetStatus(t.Id, s)), ControlReply.Fail),
            // One line of at most 80 characters (TaskText.ForRename, Deskbar-reports #74): a title with a brief below it is
            // refused, changing nothing, with the pointer to `task describe`, rather than stored whole as the title.
            ["rename", var id, var title] => TaskText.ForRename(title, id).Match(
                clean => TaskChange(service, id, t => service.Rename(t.Id, clean)), ControlReply.Fail),
            ["move", var id, var workspace] => ResolveWorkspace(service, workspace, null)
                .Match(w => TaskChange(service, id, t => service.MoveTo(t.Id, w)), ControlReply.Fail),
            // The manager's comment is its own with or without the --from-claude marker (the client adds it only when it sees
            // CLAUDECODE), never stored as the user's.
            ["comment", var id, var markdown] when byManager =>
                TaskChange(service, id, t => service.Comment(t.Id, TaskComment.ManagerAuthor, markdown)),
            // From an investigator's own folder a by-id comment is never the user's, whatever flags the client did or did not
            // mark it with (a typed `--from x` once hid it from the client's --from-claude marker): it is stored FromClaude, so
            // MemoryStops.Approved cannot read it as the user's reply. The caller's folder is the client-appended last pair.
            ["comment", var id, var markdown] when FromAnInvestigator(from) =>
                TaskChange(service, id, t => service.Comment(t.Id, Maybe<string>.None, markdown, wakes: false)),
            ["comment", var id, var markdown] => TaskChange(service, id, t => service.Comment(t.Id, Maybe<string>.None, markdown)),
            // The same command from inside a Claude session (ControlArguments.WithCaller): stored as usual, wakes no one.
            // From the manager's folder it is the manager's own comment, stored under its author and woken on, even though
            // the client marked it --from-claude (the manager is a Claude session too).
            ["comment", var id, var markdown, ControlArguments.FromClaude] when byManager =>
                TaskChange(service, id, t => service.Comment(t.Id, TaskComment.ManagerAuthor, markdown)),
            ["comment", var id, var markdown, ControlArguments.FromClaude] =>
                TaskChange(service, id, t => service.Comment(t.Id, Maybe<string>.None, markdown, wakes: false)),
            ["delete", var id] => TaskDelete(service, id),
            ["flag", var id, var flag, var state] => ParseFlag(flag, state)
                .Match(f => TaskChange(service, id, t => service.SetFlag(t.Id, f.Flag, f.On)), ControlReply.Fail),
            ["order", var id, var place] => ParsePlace(place)
                .Match(p => TaskChange(service, id, t => service.Place(t.Id, t.Quadrant, p)), ControlReply.Fail),
            // A pull request on a task by hand (task e7aa49b1, TaskPullRequests): the link is read before the task is looked up.
            ["pr", var id, var url] => AskedPullRequests.In(url) is [var link]
                ? TaskChange(service, id, t => AddPullRequest(service, t.Id, link))
                : ControlReply.Fail($"'{url}' is not a GitHub pull request link (https://github.com/<owner>/<repo>/pull/<n>)"),
            // The task's deploy pull request by hand (task 1565789d): the manager's or the user's way to register one.
            ["pr", var id, var url, "--deploy"] => AskedPullRequests.In(url) is [var link]
                ? TaskChange(service, id, t => service.AddDeployPullRequest(t.Id, link))
                : ControlReply.Fail($"'{url}' is not a GitHub pull request link (https://github.com/<owner>/<repo>/pull/<n>)"),
            // A pull request taken off a task by hand (Deskbar-reports #59), from either list.
            ["pr", var id, var url, "--remove"] => AskedPullRequests.In(url) is [var link]
                ? TaskChange(service, id, t => service.RemovePullRequest(t.Id, link))
                : ControlReply.Fail($"'{url}' is not a GitHub pull request link (https://github.com/<owner>/<repo>/pull/<n>)"),
            // A picked-up GitHub issue on a task by hand (task 4c1efc97, TaskIssues): the user's or the manager's way to have
            // Deskbar watch it for that task, the link read before the task is looked up. A pull request link goes on as
            // asked (PR comment watch, ThreadSide).
            ["issue", var id, var url] => TaskIssues.Thread(url) is [var thread]
                ? TaskChange(service, id, t => AddThread(service, t, thread))
                : ControlReply.Fail(NotAThread(url)),
            // The same for an issue the task's side FILED (task cee0092e): one filed before Deskbar knew to record it (a
            // Deskbar older than 2.6.142, or a `gh issue create` its hook did not see). It starts at comment 0 like one the
            // hook recorded, so the other side's comments already on it reach the session as news.
            ["issue", var id, var url, "--filed"] => TaskIssues.In(url) is [var issue]
                ? TaskChange(service, id, t => service.AddIssue(t.Id, issue, IssueSide.Filed))
                : ControlReply.Fail($"'{url}' is not a GitHub issue link (https://github.com/<owner>/<repo>/issues/<n>)"),
            // A deploy seen running, by the task (task 8470d176, phase 2): the remote twin of "Mark deployed" on a line's
            // menu, and the user's or the manager's way to report one a session could not (TaskBoard.MarkDeployed).
            // Its session cannot tell whether it deployed (task 485ba96b, TaskBoard.MarkDeployUnknown), by the task: the
            // manager's way to record that for a session that asked rather than said so. `--unknown` before the reason too.
            ["deployed", var id, var reason, "--unknown"] => TaskChange(service, id, t => service.MarkDeployUnknown(t.Id, reason)),
            ["deployed", var id, "--unknown", var reason] => TaskChange(service, id, t => service.MarkDeployUnknown(t.Id, reason)),
            ["deployed", var id, var note] => TaskChange(service, id, t => service.MarkDeployed(t.Id, note)),
            // A deploy recipe by the task's id (Deskbar task 30a1e404): the manager's way to hand a task's deploy check to
            // Deskbar. A page named where the id belongs is the session's form typed without its --session.
            [ControlArguments.DeployCheckVerb, var first, ..] when ControlArguments.Pages(first).Any(ControlArguments.IsWebAddress) => ControlReply.Fail(
                "task deploy-check -|<url>... is a session's form and needs --session <id>; for a task by its id it is task deploy-check <id> -|<url>... [--repo owner/name]"),
            [ControlArguments.DeployCheckVerb, var id, .. var pages] => DeployRecipes.Words(pages)
                .Match(words => TaskChange(service, id, t => service.SetDeployRecipe(t.Id, words.Urls, words.Repository, words.Commits)), ControlReply.Fail),
            ["describe", var id, var markdown] => TaskChange(service, id, t => service.Describe(t.Id, markdown)),
            ["comment-edit", var comment, var markdown] => TaskCommentEdit(service, comment, markdown),
            ["assign", var id, var who] => ParseAssignee(who)
                .Match(a => TaskChange(service, id, t => service.Assign(t.Id, a)), ControlReply.Fail),
            ["goal", var id, var goal] => TaskGoal(service, id, goal),
            // Snoozing (task 6da8d7eb): the length is read first, so a wrong one changes nothing. "tomorrow" and "monday"
            // are 09:00 on this machine's clock, as in the panel's menu (TaskSnooze).
            ["snooze", var id, var length] => TaskSnooze.Parse(length, service.Now.ToLocalTime(), TimeZoneInfo.Local.GetUtcOffset)
                .Match(until => TaskChange(service, id, t => service.Snooze(t.Id, until)), ControlReply.Fail),
            ["wake", var id] => TaskChange(service, id, t => service.Wake(t.Id)),
            // Pinned to the top of the Inbox (task be98c892, TaskBoard.PinOnTop): the twins of the line menu's "Pin to top"
            // and "Unpin". Pinning a closed task is refused; unpinning one is not, so a stale pin can still come off.
            ["pin", var id] => TaskChange(service, id, t => service.PinOnTop(t.Id, on: true)),
            ["unpin", var id] => TaskChange(service, id, t => service.PinOnTop(t.Id, on: false)),
            // Priority tasks (Deskbar task 861bbb5a, TaskBoard.SetPriority): the twin of the page's "Priority" checkbox.
            // "on" or "off", nothing else, so a typo never flips the mark the wrong way.
            ["priority", var id, var onOff] => onOff.ToLowerInvariant() switch
            {
                "on" => TaskChange(service, id, t => service.SetPriority(t.Id, on: true)),
                "off" => TaskChange(service, id, t => service.SetPriority(t.Id, on: false)),
                _ => ControlReply.Fail("task priority takes on or off: task priority <id> on|off"),
            },
            // Evergreen tasks (Deskbar task 8e5b3ab2, TaskBoard.SetEvergreen): the twin of the page's "Evergreen" checkbox.
            // "on" or "off", nothing else, as for priority.
            ["evergreen", var id, var onOff] => onOff.ToLowerInvariant() switch
            {
                "on" => TaskChange(service, id, t => service.SetEvergreen(t.Id, on: true)),
                "off" => TaskChange(service, id, t => service.SetEvergreen(t.Id, on: false)),
                _ => ControlReply.Fail("task evergreen takes on or off: task evergreen <id> on|off"),
            },
            // Reevaluate (task 3dd07539): the twin of the line's Reevaluate button. The task's session is asked to check
            // where the task stands and fix its question, status and status line; a task no session worked on refuses.
            ["reevaluate", var id] => TaskChange(service, id, t => service.Reevaluate(t.Id)),
            // Subtasks (docs/superpowers/specs/2026-11-24-subtasks-design.md): put a task under another or free it, and read
            // the family text a session on it would read.
            ["parent", var id, var parent] => TaskParent(service, id, parent),
            // A batch (TaskItem.Batch, Deskbar task efab8102): the task's own session builds its subtasks, which hand their
            // sessions over to it and get none of their own. --off makes it a plain parent again; the session form is
            // `task batch [--off] --session <id>`, for its own task.
            ["batch", var id] => TaskChange(service, id, t => BatchOn(service, t)),
            ["batch", var id, "--off"] => TaskChange(service, id, t => service.SetBatch(t.Id, on: false)),
            ["family", var id] => service.Board.Find(id).Match(t => Said(AroundOf(service, t).GetValueOrDefault(NoFamily)), ControlReply.Fail),
            // Task links (docs/superpowers/specs/2026-11-25-task-links-design.md): both ids are looked up before anything
            // changes. `duplicate` closes under close's rules, so Claude still working refuses here too.
            // Not from the manager on a pinned open task (Deskbar task 5fb35a17, TaskBoard.PinnedCloseRefusal): it closes it.
            ["duplicate", var id, _] when byManager && service.Board.Find(id) is { IsSuccess: true } duplicated && duplicated.Value is { IsOpen: true, PinnedOnTop: true } =>
                ControlReply.Fail(TaskBoard.PinnedCloseRefusal),
            ["duplicate", var id, var of] => service.Board.Find(of)
                .Match(o => TaskChange(service, id, t => service.MarkDuplicate(t.Id, o.Id)), ControlReply.Fail),
            ["relate", var id, var other] => service.Board.Find(other)
                .Match(o => TaskChange(service, id, t => service.Relate(t.Id, o.Id)), ControlReply.Fail),
            ["unrelate", var id, var other] => service.Board.Find(other)
                .Match(o => TaskChange(service, id, t => service.Unrelate(t.Id, o.Id)), ControlReply.Fail),
            // Fixed by (Deskbar task 29187cc1): Petre's form of the link, as the panel's "Fixed by…" makes it, and its removal.
            ["fixed-by", var id, var by] => service.Board.Find(by)
                .Match(o => TaskChange(service, id, t => service.MarkFixedBy(t.Id, o.Id)), ControlReply.Fail),
            ["unfix", var id] => TaskChange(service, id, t => service.UnmarkFixedBy(t.Id)),
            ["go", var id] => WithSessions(c => TaskChange(service, id, c.Go)),
            // The task in a window of its own (task dca4ebeb), as "Open in window" on a line's menu does. The task is found
            // first, so an unknown id refuses before any window opens; the reply is the task.
            ["open", var id] => TaskChange(service, id, task => openTaskWindow is { } open ? open(task) : Result.Failure(TaskWindowUnavailable)),
            // The "Start a Deskbar task" button (Deskbar task 05f05836): the url is checked here, at once, so a bad one is
            // refused before anything runs (TaskLink.ThreadOf accepts only a github.com issue or pull request); the canonical
            // thread goes to the app, which makes or finds the task in the background and opens its window.
            ["new-from", var url] => TaskLink.ThreadOf(url).Match(
                thread => openThreadTask is { } open
                    ? open(thread).Match(() => Said($"Opening a task for {thread.Label}."), ControlReply.Fail)
                    : ControlReply.Fail(NewFromUnavailable),
                () => ControlReply.Fail($"{url} is not a GitHub issue or pull request link.")),
            // The same in a new throwaway workspace below the one in front (Deskbar task fdbc8832), as "Open in a new
            // workspace" on a line's menu does.
            ["open", var id, "--new-workspace"] => TaskInNewWorkspace(service, id),
            ["open", "--new-workspace", var id] => TaskInNewWorkspace(service, id),
            // Deskbar task 683b662c: the twin of "Own workspace" on a line's menu and of the bar line's offer chip.
            ["own-workspace", var id] => TaskChange(service, id,
                task => makeOwnWorkspace is { } make ? make(task) : Result.Failure(TaskWindowUnavailable)),
            // Task 5016d533: the line menus' "Copy link", as markdown for a pull request or an issue. The link is the web form
            // (TaskLink.Web), the one GitHub keeps; clicked, it opens the task in Deskbar through the deskbar: protocol.
            ["link", var id] => service.Board.Find(id).Match(t => Said(TaskLink.Markdown(t.Id)), ControlReply.Fail),
            ["start", var id] => WithSessions(c => TaskStart(service, c, id, Maybe<string>.None, Maybe<string>.None)),
            // The line menu's "Sort it out" / "Sort it out again" (final review, I3; TaskSortOut): the sort-out session on an
            // existing free task.
            ["sort-out", var id] => WithSessions(c => TaskSortOut(service, c, id)),
            // Task baf83d68: the task goes now, past the usage pace and every hold, as the user's own click (the line menu's
            // Start anyway); and its session stopped and held until it is started again (the menu's Hold).
            ["start", var id, "--anyway"] => WithSessions(c => TaskStartAnyway(service, c, id, Maybe<string>.None)),
            // --folder beside --anyway (task 80d999cf, review): a held task with no session and several folders had no way
            // back, since --anyway alone names the folders and a plain start with --folder refuses the hold.
            ["start", var id, "--anyway", "--folder", var folder] => WithSessions(c => TaskStartAnyway(service, c, id, Folder(folder) ?? folder)),
            ["start", var id, "--folder", var folder, "--anyway"] => WithSessions(c => TaskStartAnyway(service, c, id, Folder(folder) ?? folder)),
            ["hold", var id] => WithSessions(c => TaskChange(service, id, t => t.IsOpen ? c.Hold(t, false) : Result.Failure(ClosedTaskRefusal))),
            // Held until the usage limits are back, then carried on by itself (task baf83d68, Petre's pick "a" on 2026-12-01).
            ["hold", var id, "--until-limits"] => WithSessions(c => TaskChange(service, id, t => t.IsOpen ? c.Hold(t, true) : Result.Failure(ClosedTaskRefusal))),
            ["start", var id, "--folder", var folder] => WithSessions(c => TaskStart(service, c, id, Folder(folder) ?? folder, Maybe<string>.None)),
            ["start", var id, "--model", var model] => WithSessions(c => TaskStart(service, c, id, Maybe<string>.None, model)),
            ["start", var id, "--folder", var folder, "--model", var model] => WithSessions(c => TaskStart(service, c, id, Folder(folder) ?? folder, model)),
            ["start", var id, "--model", var model, "--folder", var folder] => WithSessions(c => TaskStart(service, c, id, Folder(folder) ?? folder, model)),
            ["open-session", var id, var sessionId] => WithSessions(c => TaskOpenSession(service, c, id, sessionId)),
            // Recurring tasks (docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, task 0b78269e): the id form, for
            // Petre and the manager (which may set a repeat but still not finish anything). The session's own form is in
            // SessionTask. Goes through WithSessions because the folder candidates and FolderExists are the app's.
            ["repeat", var id, .. var more] => WithSessions(c => TaskRepeatReply(service, service.Board.Find(id), more,
                t => c.Folders(t) is [var only] ? Result.Success(only) : Result.Failure<string>(FolderRefusal(c.Folders(t))), c.FolderExists)),
            // The bar's Manager button's twin (manager session design, "The button"): the App's one Manager command,
            // which answers at once; the window comes once today's manager is attached, started or resumed.
            ["manager"] => WithSessions(c => Reply(c.Manager(), () => new { opening = true })),
            // The manager page's Compact and Clear (task 3cd6deba): /compact on today's manager, or a new manager in its
            // place. Both answer at once; a later failure is told in a message, as the page's buttons do.
            ["manager", "compact"] => WithSessions(c => Reply(c.CompactManager(), () => new { compacting = true })),
            ["manager", "clear"] => WithSessions(c => Reply(c.ClearManager(), () => new { clearing = true })),
            // The task inspector on demand (task 9a61011a, the manager page's Inspect): today's manager is woken with what
            // Deskbar finds wrong across the board. Answers at once; the findings go with the next poll.
            ["manager", "inspect"] => WithSessions(c => Reply(c.InspectManager(), () => new { inspecting = true })),
            // An assistant's page out of the dock into a window of its own, and back (Deskbar task 1aae707f, the page's Undock
            // and Dock). The project by name or id; none, the one the app picks (the shown one, or the only undocked one).
            ["manager", "undock"] => WithSessions(c => Reply(c.UndockManager(Maybe<Guid>.None), () => new { undocked = true })),
            ["manager", "undock", var project] => WithSessions(c => ForProject(project, id => c.UndockManager(id), name => new { undocked = name })),
            ["manager", "dock"] => WithSessions(c => Reply(c.DockManager(Maybe<Guid>.None), () => new { docked = true })),
            ["manager", "dock", var project] => WithSessions(c => ForProject(project, id => c.DockManager(id), name => new { docked = name })),
            // A session line's Compact and Clear (task 3cd6deba), named by the session's full or short id as open-session.
            ["compact-session", var id, var sessionId] => WithSessions(c => TaskSessionStep(service, id, sessionId, c.CompactSession)),
            ["clear-session", var id, var sessionId] => WithSessions(c => TaskSessionStep(service, id, sessionId, c.ClearSession)),
            // A session line's Phone in the task window (Deskbar task c1c2d155): Remote Control on in the session named (full
            // or short id), or with none in the task's live session that joined last. The link lands in the task's thread.
            // The user's command, and the manager's on the user's word: a call from any other Claude session (its client
            // sends --caller-session) is refused before anything is looked up (Deskbar task 52d178d2, see
            // SessionRemoteControlRefusal). Typed into this arm's guard so both forms below are covered.
            ["remote-control", ..] when caller is not null && !byManager => ControlReply.Fail(SessionRemoteControlRefusal),
            ["remote-control", var id] => WithSessions(c => TaskChange(service, id, t => c.RemoteControlOn(t, Maybe<string>.None))),
            ["remote-control", var id, var sessionId] => WithSessions(c => TaskChange(service, id, t => c.RemoteControlOn(t, sessionId))),
            _ => ControlReply.Fail($"Wrong arguments for task.\n{TaskUsage()}"),
        };
    }

    // The manager's `task ask` and `task answered` (ManagerQuestion): the record ManagerQuestion worked out is stored, and
    // the reply is the question now open (null once answered), so the manager sees what the user sees. Storing the
    // record raises the state's change, which repaints the manager line on the bar and in the panel.
    ControlReply ManagerAsked(Maybe<Guid> assistant, Result<ManagerRecord> record) => record.Match(
        kept =>
        {
            StoreManagerRecord(assistant, kept);
            return Success(new { managerQuestion = kept.Question, askedAt = kept.AskedAt });
        },
        ControlReply.Fail);

    // The manager's `task ask - --task <id>`: the task found by its id or prefix (an unknown or ambiguous one refuses, and
    // nothing is stored), then the question tied to it. A closed task refuses too: the line would clear at the next tick.
    ControlReply ManagerAskedAbout(TaskService service, Maybe<Guid> assistant, string question, string about) =>
        ManagerAsked(assistant, service.Board.Find(about)
            .Ensure(task => task.IsOpen, $"Task {about} is closed: there is nothing left to answer on it, so ask without --task")
            .Bind(task => ManagerQuestion.Ask(Maybe.From(ManagerRecordOf(assistant)), question, service.Now, task.Id)));

    // `task stats [--days <n>]` (TaskStats): what the panel's Stats view draws, as JSON. Each task is its id, title and
    // status, so a caller can `task show` or `task go` any of them; the median is in hours, rounded to a tenth.
    // Every task with a cost recorded (task b0fd7957), open and closed, costliest first: the rows of `task costs`.
    static IReadOnlyList<(TaskItem Task, TaskCost Cost)> Costed(TaskService service) =>
        service.Board.Tasks.Where(t => t.Cost.HasValue).Select(t => (Task: t, Cost: t.Cost.Value))
            .OrderByDescending(found => found.Cost.Dollars).ToArray();

    // One task's cost as JSON (task b0fd7957): enough of the task to analyse it by (id, title, status, workspace, when it
    // was made and last changed), the totals, and with withSplit the split by model and by local day.
    object CostOf(TaskItem task, TaskCost cost, bool withSplit) => new
    {
        id = task.Id,
        title = task.Title,
        status = StatusName(task.Status),
        workspace = WorkspaceNameOf(task.WorkspaceId),
        created = task.Created,
        updatedAt = task.UpdatedAt,
        sessions = task.Sessions.Select(s => s.Id).Distinct().Count(),
        dollars = cost.Dollars,
        tokens = cost.Tokens,
        input = cost.Input,
        written = cost.Written,
        read = cost.Read,
        output = cost.Output,
        calls = cost.Calls,
        largestContext = cost.LargestContext,
        through = cost.Through,
        models = withSplit ? cost.Models.Select(m => new { model = m.Model, tokens = m.Tokens, dollars = m.Dollars }).ToArray() : null,
        days = withSplit ? cost.Days.Select(d => new { day = d.Day.ToString("yyyy-MM-dd"), tokens = d.Tokens, dollars = d.Dollars }).ToArray() : null,
        bySession = withSplit
            ? cost.Sessions.Select(s => new { session = s.Session, dollars = s.Dollars, tokens = s.Input + s.Written + s.Read + s.Output, calls = s.Calls, through = s.Through }).ToArray()
            : null,
    };

    // `task costs --csv` (task b0fd7957): one line per task for a spreadsheet, invariant culture so a decimal point is a
    // point on every machine, and every text field quoted with its quotes doubled (RFC 4180), since titles carry commas.
    string CostsCsv(IReadOnlyList<(TaskItem Task, TaskCost Cost)> rows) =>
        string.Join("\r\n",
            new[] { "id,title,status,workspace,created,updated,sessions,dollars,tokens,input,written,read,output,calls,largest_context,through,top_model" }
                .Concat(rows.Select(r => string.Join(",",
                    r.Task.Id.ToString(), Quoted(r.Task.Title), StatusName(r.Task.Status), Quoted(WorkspaceNameOf(r.Task.WorkspaceId) ?? ""),
                    Stamp(r.Task.Created), Stamp(r.Task.UpdatedAt),
                    r.Task.Sessions.Select(s => s.Id).Distinct().Count().ToString(CultureInfo.InvariantCulture),
                    r.Cost.Dollars.ToString("0.0000", CultureInfo.InvariantCulture),
                    Invariant(r.Cost.Tokens), Invariant(r.Cost.Input), Invariant(r.Cost.Written), Invariant(r.Cost.Read),
                    Invariant(r.Cost.Output), Invariant(r.Cost.Calls), Invariant(r.Cost.LargestContext), Stamp(r.Cost.Through),
                    Quoted(r.Cost.Models.Select(m => m.Model).FirstOrDefault() ?? "")))));

    // `task costs --window` and `--since` (task 57d6d241, SpentSince) as JSON: the period (since, through, whether it is the
    // limit window and whether its start was worked out from the calls rather than read from the meter), the five-hour
    // reading it came from, the totals, and one row per session and task, costliest first. A row's task is null for a
    // session on no task (the manager, an investigator, Petre's own sessions); its project is the Claude Code project
    // folder the session's transcript is in, which says where it ran.
    static ControlReply SpentReply(TaskService service, Result<SpentSince> spent) =>
        spent.Match(
            found => Success(new
            {
                since = found.Since,
                through = found.Through,
                window = found.Window,
                estimatedStart = found.EstimatedStart,
                fiveHour = found.FiveHour is { } reading
                    ? new { percent = reading.Percent, resetsAt = reading.ResetsAt, readAt = reading.ReadAt }
                    : null,
                dollars = found.Dollars,
                tokens = found.Tokens,
                calls = found.Calls,
                bySession = found.Parts.Select(part => new
                {
                    session = part.Session,
                    project = part.Project,
                    task = part.Task.Bind(id => service.Board.Tasks.TryFirst(t => t.Id == id))
                        .Map(t => new { id = t.Id, title = t.Title, status = StatusName(t.Status) })
                        .GetValueOrDefault(),
                    dollars = part.Dollars,
                    tokens = part.Tokens,
                    input = part.Input,
                    written = part.Written,
                    read = part.Read,
                    output = part.Output,
                    calls = part.Calls,
                    first = part.First,
                    last = part.Last,
                }).ToArray(),
            }),
            ControlReply.Fail);

    static string Quoted(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";

    static string Stamp(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    static string Invariant(long n) => n.ToString(CultureInfo.InvariantCulture);

    static ControlReply TaskStatsReply(TaskService service, int days)
    {
        var stats = TaskStats.Of(service.Board, service.Now, TimeZoneInfo.Local, days);
        object Brief(TaskItem t) => new { id = t.Id, title = t.Title, status = StatusName(t.Status) };
        return Success(new
        {
            openNow = stats.OpenNow,
            addedLast7Days = stats.AddedThisWeek,
            finishedLast7Days = stats.FinishedThisWeek,
            medianHoursToFinish = stats.MedianToFinish.HasValue ? Math.Round(stats.MedianToFinish.Value.TotalHours, 1) : (double?)null,
            estimated = stats.Estimated,
            // The Stats view's money (task b6afd4f1): what was spent in the last 7 local days and the costliest tasks then.
            spentLast7Days = stats.SpentThisWeek,
            costliestLast7Days = stats.Costliest.Select(s => new { id = s.Task.Id, title = s.Task.Title, status = StatusName(s.Task.Status), dollars = s.Dollars }).ToArray(),
            days = stats.Days.Select(d => new
            {
                date = d.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                openAtEnd = d.OpenAtEnd,
                added = d.Added.Select(Brief).ToArray(),
                finished = d.Finished.Select(Brief).ToArray(),
            }).ToArray(),
        });
    }

    // `tasks-window show|hide`: the tasks panel docked beside the bar, opened as the bar's "All tasks" opens it, or
    // closed. The verb keeps its old name, so scripts written for the floating window still work.
    // `tasks-window list|matrix`: the window's view switch (Task 12, Ruling 28), a remembered setting
    // (AppState.TasksMatrix), so it needs no window to set. Only the four literal words; anything else is the usage
    // line and asks the app nothing.
    // `tasks-window inbox` (task 740a2231): the Inbox view, remembered in the panel's state (TasksPanelState.Inbox), the
    // switch's Inbox button's twin; list and matrix leave it, as their buttons do.
    ControlReply TasksWindow(string state) => state.ToLowerInvariant() switch
    {
        "list" => Reply(manager.SetTasksMatrix(false).Bind(() => SetInbox(false)), () => new { matrix = false, inbox = false }),
        "matrix" => Reply(manager.SetTasksMatrix(true).Bind(() => SetInbox(false)), () => new { matrix = true, inbox = false }),
        "inbox" => Reply(SetInbox(true), () => new { inbox = true }),
        "show" or "hide" when setTasksWindow is null => ControlReply.Fail("This copy of Deskbar has no tasks panel."),
        "show" => Reply(setTasksWindow!(true), () => new { shown = true }),
        "hide" => Reply(setTasksWindow!(false), () => new { shown = false }),
        // The Stats view (task 521d2b07), opening the panel if it was hidden. Not remembered, unlike list and matrix.
        "stats" => showTasksStats is null
            ? ControlReply.Fail("This copy of Deskbar has no tasks panel.")
            : Reply(showTasksStats(), () => new { shown = true, stats = true }),
        _ => ControlReply.Fail(ControlUsage.LineFor("tasks-window")),
    };

    // `tasks-window sort own|longest|recent|costliest|cheapest` (task b6afd4f1): the List's Cost and Age headers' and the
    // Inbox's Sort menu's twin, kept with the panel's state (TasksPanelState.Sort, TaskSorts has the rules). Like list and
    // matrix it needs no window: the panel reads it at its next draw.
    ControlReply TasksWindowSort(string how)
    {
        var sort = how.ToLowerInvariant() switch
        {
            "own" => TaskSort.Own,
            "longest" => TaskSort.LongestFirst,
            "recent" => TaskSort.RecentFirst,
            "costliest" => TaskSort.CostliestFirst,
            "cheapest" => TaskSort.CheapestFirst,
            _ => (TaskSort?)null,
        };
        return sort is not { } picked
            ? ControlReply.Fail(ControlUsage.LineFor("tasks-window"))
            : Reply(manager.SaveTasksPanel((manager.State.TasksPanel ?? Persistence.TasksPanelState.Default) with { Sort = picked }),
                () => new { sort = how.ToLowerInvariant() });
    }

    // The Inbox view on or off, kept with the rest of the panel's state; a no-op when it already is.
    Result SetInbox(bool on) =>
        manager.SaveTasksPanel((manager.State.TasksPanel ?? Persistence.TasksPanelState.Default) with { Inbox = on });

    // The client's `--from <folder>` is always last (WithCallerFolder appends it to every `task` call, even one that
    // already has a --from), so the LAST pair is the caller and is taken off the end. Any earlier `--from <folder>` pair
    // was typed by the caller and is dropped (final review, item 4): the manager's allow rule matches
    // `<shim> task close <id> --from C:/x`, and taking that typed folder as the caller made the manager someone else.
    // Nothing legitimate types --from on a `task` call; the hooks pass it to claude-hook and claude-wait only.
    static (string[] Args, string? From) SplitFrom(string[] rest) =>
        rest is [.. var words, "--from", var folder] ? (WithoutFrom(words), folder) : (rest, null);

    // Whether the caller's folder is the usage or the memory investigator's.
    bool FromAnInvestigator(string? from) => IsInvestigatorFolder(Folder(from)) || IsMemoryInvestigatorFolder(Folder(from));

    static string[] WithoutFrom(string[] words) => words switch
    {
        [] => [],
        ["--from", _, .. var tail] => WithoutFrom(tail),
        [var head, .. var tail] => [head, .. WithoutFrom(tail)],
    };

    // Every line of the Tasks section, as `deskbar.cmd task <form>`.
    static string TaskUsage() => string.Join("\n", ControlUsage.Sections.SelectMany(s => s.Commands)
        .Where(c => c.Verb == "task").Select(c => $"usage: deskbar.cmd task {c.Arguments}"));

    static string StatusName(TaskStatus status) => StatusNames.First(n => n.Status == status).Name;

    // `task issue <url>` without --filed (PR comment watch, spec "Rules"): an issue goes on as picked up, as before; a
    // pull request as ASKED, a thread the session (or the user for the task) joined some other way than the hook saw, so
    // the reply on it wakes the task's session. A pull request is never "picked up" by hand: the inbox does that.
    static IssueSide ThreadSide(IssueLink thread) => thread.Kind == IssueKind.PullRequest ? IssueSide.Asked : IssueSide.Picked;

    // Both `task issue` forms add through here. Review fix 2: a pull request the task already has in any role (Known: its
    // own, a deploy one, or a watched thread) is left as it is and the command succeeds, as one already on the task always
    // did. An own pull request still waiting to be seeded has no thread yet, and an Asked one in its place would get the
    // close and merge lines an own pull request must not get, and make the later Author seed a no-op on the same key.
    static Result AddThread(TaskService service, TaskItem task, IssueLink thread) =>
        thread.Kind == IssueKind.PullRequest && Known(task, thread)
            ? Result.Success()
            : service.AddIssue(task.Id, thread, ThreadSide(thread));

    // The refusal for a `task issue` argument that is not one issue or pull request link.
    static string NotAThread(string url) =>
        $"'{url}' is not a GitHub issue or pull request link (https://github.com/<owner>/<repo>/issues/<n> or .../pull/<n>)";

    // A watched thread's side as `task list` names it: each side its own word, so a caller tells an asked pull request
    // from the task's own one.
    static string SideWord(IssueSide side) =>
        side switch
        {
            IssueSide.Filed => "filed",
            IssueSide.Picked => "picked",
            IssueSide.Author => "author",
            IssueSide.Asked => "asked",
            IssueSide.Briefing => "briefing",
            _ => throw new ArgumentOutOfRangeException(nameof(side), side, "a side every thread is on"),
        };

    // The forms that finish a task, which the manager may not run. `status ... closed` is refused by ParseStatus for
    // everyone; for the manager it gets the manager's refusal too, so the answer is the same however it is spelled.
    // The plain `close <id>` is not here (task a2e7022d): the manager may close a task that is already Done, which only
    // the task can tell, so its arm in Task checks that (ManagerSession.MayClose). Past the guards (--anyway,
    // --stop-claude) a close ends work that is not done, and stays refused.
    // `task merge-commands`: the pull requests the tasks ask him to merge (MergeCommands.Ready, the list the project line's
    // button showed before it became the merge-commands skill), all of them or one repository's, as plain text the skill
    // shows him. A hosted session's call is carried to the PC that keeps the task list, like every `task` command
    // (HostedCommand), so the skill reads the same list on a server.
    static ControlReply MergeCommandsReply(TaskService service, string repository) =>
        new(ControlReply.Ok, MergeCommands.Text(string.IsNullOrWhiteSpace(repository) ? "Every repository" : repository.Trim(),
            MergeCommands.In(MergeCommands.Ready(service.Board.Tasks), repository),
            link => RepoWatch.Held(link, service.Watch, service.Board, service.Now),
            link => RepoWatch.GreenHead(link, service.Watch)));

    // `task red-main holds owner/name#12 [--base <branch>]`: why that pull request should not merge now, or nothing when it may (exit 0 either
    // way). The merge loop's script asks it before each merge (MergeLoop.Script, Deskbar-reports #172), so the answer is one
    // line and an empty one means go.
    static ControlReply RedMainHolds(TaskService service, string pull, Maybe<string> baseBranch) =>
        PullOf(pull).ToResult($"'{pull}' is not a pull request: write owner/name#number")
            .Match(link => new ControlReply(ControlReply.Ok, RepoWatch.HeldByRedMain(link, service.Watch, service.Board, service.Now, baseBranch).GetValueOrDefault("")),
                ControlReply.Fail);

    static Maybe<PullRequestLink> PullOf(string text) =>
        System.Text.RegularExpressions.Regex.Match(text.Trim(), @"^(?<owner>[A-Za-z0-9_.-]+)/(?<repo>[A-Za-z0-9_.-]+)#(?<n>\d{1,9})$") is { Success: true } m
            ? new PullRequestLink(m.Groups["owner"].Value, m.Groups["repo"].Value, int.Parse(m.Groups["n"].Value))
            : Maybe<PullRequestLink>.None;

    static bool FinishesATask(string[] args) => args switch
    {
        ["close", _, "--stop-claude"] or ["close", _, "--anyway"] or ["delete", _] => true,
        ["status", _, var status] => status.Trim().ToLowerInvariant() is "done" or "closed",
        // `repeat <id> off` ends a task that is between runs, or waiting on one of the repeat's own questions, as Done
        // (TaskService.ClearRepeat), so it finishes one. The
        // manager cannot tell whether a task is between runs, so it is refused for every task (recurring tasks, 0b78269e).
        ["repeat", _, var off] => off.Trim().Equals("off", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    // The comment forms the manager may not run (ManagerSession.CommentRefusal): editing a comment's text, and settling
    // one, which is the user's call. Matched on the verb alone, so a malformed call gets the same answer.
    static bool TouchesAComment(string[] args) => args is ["comment-edit", ..] or ["comment-settle", ..];

    // The four names `status` takes; closed and anything else are refused before the task is looked up.
    static Result<TaskStatus> ParseStatus(string name) =>
        name.Trim().ToLowerInvariant() switch
        {
            "closed" => Result.Failure<TaskStatus>("Use close to close a task"),
            var lower => StatusNames.Where(n => n.Name == lower && n.Status != TaskStatus.Closed)
                .Select(n => Result.Success(n.Status))
                .DefaultIfEmpty(Result.Failure<TaskStatus>($"'{name}' is not a status; use backlog, in-progress, waiting or done"))
                .First(),
        };

    // `important|urgent` and `on|off`, in any case; both are checked before the task is looked up.
    static Result<(TaskFlag Flag, bool On)> ParseFlag(string flag, string state) =>
        (flag.Trim().ToLowerInvariant(), state.Trim().ToLowerInvariant()) switch
        {
            ("important", ("on" or "off") and var on) => (TaskFlag.Important, on == "on"),
            ("urgent", ("on" or "off") and var on) => (TaskFlag.Urgent, on == "on"),
            ("important" or "urgent", _) => Result.Failure<(TaskFlag, bool)>($"'{state}' is not on or off"),
            _ => Result.Failure<(TaskFlag, bool)>($"'{flag}' is not a flag; use important or urgent"),
        };

    // `me` or `claude`, in any case (Ruling 57). A colleague is not assignable from here yet.
    static Result<Assignee> ParseAssignee(string who) =>
        who.Trim().ToLowerInvariant() switch
        {
            "me" => Assignee.Me,
            "claude" => Assignee.Claude,
            _ => Result.Failure<Assignee>($"'{who}' is not an assignee; use me or claude"),
        };

    // `top`, `end` or a position counted from 1. Zero and below are refused rather than read as the top, since they
    // are more likely a script counting from 0 than a wish for the top.
    static Result<TaskPlace> ParsePlace(string place) =>
        place.Trim().ToLowerInvariant() switch
        {
            "top" => TaskPlace.Top,
            "end" => TaskPlace.End,
            var n when int.TryParse(n, out var position) && position >= 1 => TaskPlace.At(position),
            _ => Result.Failure<TaskPlace>($"'{place}' is not a place; use top, end or a position from 1"),
        };

    // --- the JSON shape of a task ------------------------------------------------------------------

    // One task as `list` prints it and every other verb answers with it. `claudes` is whether a session has worked on
    // it, `sessions` who did (live or ended), `comments` the thread's length, `thread` the comments themselves.
    // `important`, `urgent`, `quadrant` and `order` are Task 12's (see the header). Describe reads the order off the
    // live board, so every verb's reply says where the task is now.
    //
    // `withText` is on for `list` and `show`: each thread entry then carries the comment's text (below). Every other verb
    // answers with the thread's ids alone, because a session runs `task status-line` every turn and would otherwise read
    // the whole thread back each time (final review of the images branch: one live thread was 12.6k characters).
    //
    // `join` is in between (WithFamily, Deskbar task b4e8c1ca): the text of the UNSETTLED comments only. It is what a
    // session reads when it takes a task up, and a comment the user left before the first session started reached that
    // session as an id with no words; only a session that also ran `task show` ever read it. Unsettled is what still
    // wants an answer. Settled comments stay ids: a session re-runs `task join` to reopen a long-lived task (the
    // briefing's "task join puts it back in progress"), and the whole thread each time would cost what the ids-only
    // rule saves, and past Claude Code's Bash output cap be cut, losing the very comments it was printed for. A new
    // session that needs the history is sent to `task show` by its first message (ClaudeStart.CarryOn).
    object Describe(TaskItem task) => Describe(task, withText: _ => false);

    // A RECURRING TASK'S HISTORY IS CUT TO ITS LATEST PART (Deskbar-reports #189). Every run adds a session and a few status
    // changes and nothing ever takes them off, so an hourly task had 103 ended sessions (18 KB) and 206 status changes
    // (36 KB) around a thread of 2 KB. The calling agent's output was cut off before the thread, and every run paid for the
    // rest. So each reply prints every live session, the last EndedShown ended ones and, in `show` and `list`, the last
    // StatusLogShown changes. `sessionsLeftOut` and `statusLogLeftOut` say how many are missing and how to get them, and
    // are null when nothing is. `task show <id> --all` prints everything. The board itself keeps everything.
    const int EndedShown = 5;
    const int StatusLogShown = 20;

    // The live sessions and the latest ended ones, in the task's own order. Latest by when each ended: a session that
    // joined long ago and ended last is still the one to look at.
    static IReadOnlyList<TaskSession> SessionsShown(TaskItem task)
    {
        var latest = task.Sessions.Where(s => !s.IsLive).OrderByDescending(s => s.Ended.Value).Take(EndedShown).ToArray();
        return task.Sessions.Where(s => s.IsLive || latest.Any(l => ReferenceEquals(l, s))).ToArray();
    }

    // "98 earlier ended sessions; task show d4c973c5 --all prints them", or null when none is left out.
    static string? LeftOut(TaskItem task, int count, string what) =>
        count > 0 ? $"{count} earlier {what}{(count == 1 ? "" : "s")}; task show {task.Id.ToString()[..8]} --all prints everything" : null;

    // WHAT `TASK STATUS-LINE` AND `TASK DONE` ANSWER (Deskbar-reports #189): the task named, and the fields the command can
    // have changed. A session runs status-line many times a run and already knows its task, whose description alone can be
    // several KB. `task show` has the rest.
    static object Progress(TaskItem task) => new
    {
        id = task.Id,
        title = task.Title,
        status = StatusName(task.Status),
        statusLine = task.StatusLine,
        updatedAt = task.UpdatedAt,
    };

    // WHY A TASK WAITS TO START (task 0a64f87a). A start or resume with no free slot waits in ClaudeSessions' queue, in
    // memory, and the task keeps its status (a started backlog task stays in the backlog until its session joins). The
    // only trace on the task is the status line Deskbar writes, "Waits to start: " or "Waits to resume: " and the reason
    // (UsagePace.WaitReason): the cap's "6 task sessions are running...", the pace's, the reserve's or the busy machine's.
    // A wake that waits for a slot in CommentWaker (TaskService.WaitsForSlot, task bb52a87a) writes no line, so it is
    // named here in words of its own, and so is a carry-on that waits only for its turn (CarryOnWait, CarryOnHold.Turn), as
    // the panel's queue mark counts both (InboxMarks.SlotWait). Only an open task waits: a closed one's leftover line means
    // nothing. Unlike the panel's queued count, a start the usage or the busy machine holds is listed too, with that
    // reason: "is it queued, and why" is the question this answers.
    Maybe<string> WaitsToStart(TaskItem task) =>
        !task.IsOpen ? Maybe<string>.None
        : UsagePace.WaitReason(task.StatusLine) is { HasValue: true } reason ? reason
        : CarryOnWait.HeldBy(task.StatusLine, CarryOnHold.Turn) ? "told to carry on, waits for its turn"
        // A wake the usage holds, not a slot (Deskbar task a70d8864, TaskService.WakeHeldByUsage): the pace's or the
        // reserve's own words, "week reserve until Fri 10:00", so the list says what it waits for and until when.
        : task.Assignee.IsClaude && tasks?.WakeHeldByUsage(task.Id) is { HasValue: true } usage ? $"its wake waits for the usage: {usage.Value}"
        : task.Assignee.IsClaude && tasks?.WaitsForSlot(task.Id) == true ? "its wake waits for a free slot"
        : Maybe<string>.None;

    // How many closed tasks `task list --closed --brief` prints, the latest closed first (see "THE BRIEF FORMS").
    const int BriefClosed = 300;

    // The brief form's lines: "<id8> <status> <workspace>: <title> | <status line, or the start of the description>",
    // with a subtask's parent and a duplicate's original named at the end, so each line stands alone.
    string BriefLines(IEnumerable<TaskItem> listed) =>
        string.Join('\n', listed.Select(task =>
        {
            var detail = task.StatusLine.Trim() is { Length: > 0 } line
                ? line
                : TaskImages.Split(TaskAudio.Strip(task.Description)).Text;
            var tail = BriefCut(detail, 120) is { Length: > 0 } text ? $" | {text}" : "";
            var parent = task.ParentId.Map(p => $" (subtask of {p.ToString()[..8]})").GetValueOrDefault("");
            var duplicate = task.DuplicateOf.Map(d => $" (duplicate of {d.ToString()[..8]})").GetValueOrDefault("");
            return $"{task.Id.ToString()[..8]}  {StatusName(task.Status)}  {WorkspaceNameOf(task.WorkspaceId) ?? "-"}: {BriefCut(task.Title, 120)}{tail}{parent}{duplicate}";
        }));

    static string BriefCut(string text, int limit) =>
        text.ReplaceLineEndings(" ").Trim() is var line && line.Length > limit ? line[..(limit - 1)].TrimEnd() + "…" : line;

    // `task show` alone carries the status log (Deskbar task 7cbffc3d): `task join` and the session forms print the task
    // on every call, and a long-lived task's history would cost tokens there for nothing.
    // So it is added here, after the rest, rather than printed as null everywhere else.
    // Cut to its latest changes unless `all` (see "A RECURRING TASK'S HISTORY" above).
    object Listed(TaskItem task, bool all = false)
    {
        var shown = System.Text.Json.JsonSerializer.SerializeToNode(Describe(task, withText: _ => true, all), Json)!.AsObject();
        var log = all ? task.StatusLog : task.StatusLog.TakeLast(StatusLogShown).ToArray();
        shown["statusLogLeftOut"] = LeftOut(task, task.StatusLog.Count - log.Count, "status change");
        shown["statusLog"] = System.Text.Json.JsonSerializer.SerializeToNode(StatusLogOf(log), Json);
        return shown;
    }

    // Every status change with who did it and why (Deskbar task 7cbffc3d, StatusChange): by is you, claude, manager,
    // command or deskbar, null when nobody was named (every change logged before this existed); session is the Claude
    // session's id; why is markdown, its image paths made absolute like a comment's.
    object[] StatusLogOf(IEnumerable<StatusChange> log) =>
        log.Select(c => (object)new
        {
            at = c.At,
            from = StatusName(c.From),
            to = StatusName(c.To),
            by = c.By.Map(b => b.ToString().ToLowerInvariant()).GetValueOrDefault(),
            session = c.Session.GetValueOrDefault(),
            why = c.Why.Map(Expanded).GetValueOrDefault(),
        }).ToArray();

    object Joined(TaskItem task) => Describe(task, withText: c => c.Settled.HasNoValue);

    object Describe(TaskItem task, Func<TaskComment, bool> withText, bool all = false) => new
    {
        id = task.Id,
        title = task.Title,
        workspace = WorkspaceNameOf(task.WorkspaceId),
        status = StatusName(task.Status),
        statusLine = task.StatusLine,
        // Why its start or resume is queued, or null while nothing queues it (task 0a64f87a, WaitsToStart).
        waitsToStart = WaitsToStart(task).GetValueOrDefault(),
        // Where its sessions start (TaskItem.StartOn, `--on`), or null for the repo's setting (Deskbar-reports #101): the
        // session that filed it with --on reads its pin back here.
        startOn = task.StartOn.GetValueOrDefault(),
        question = task.Question.GetValueOrDefault(),
        // Task a87891ca: the question is a deploy hand-over (`task ask --deploy`), not something to answer.
        questionIsDeploy = task.QuestionIsDeploy,
        claudes = task.IsClaudes,
        // hosted and endedByYou (Deskbar task a72cc5e5): "live: false" alone did not let the manager tell a session a comment
        // still reaches (one of this PC, resumed with it; one on the other PC whose server still keeps it) from one nothing
        // reaches (ended by the user, CommentWake.EndedByUserNote; on the other PC and no longer kept there, HostedEndedNote).
        // Only the latest ended ones unless `all` (see "A RECURRING TASK'S HISTORY" above).
        sessionsLeftOut = all ? null : LeftOut(task, task.Sessions.Count - SessionsShown(task).Count, "ended session"),
        sessions = (all ? task.Sessions : SessionsShown(task)).Select(s => new { id = s.Id, folder = s.Folder, live = s.IsLive, hosted = s.Hosted, endedByYou = s.EndedByUser }).ToArray(),
        comments = task.Comments.Count,
        updatedAt = task.UpdatedAt,
        important = task.Important,
        urgent = task.Urgent,
        // Ruling 57: who the task is on, "me" or "claude" (a colleague, later, by id).
        assignee = task.Assignee.Id,
        // Ruling 58: his description (markdown, "" for none), and the thread's comment ids with who wrote each, which
        // `comment-edit` takes, "deskbar" for Deskbar's own lines. Images in tasks (docs/superpowers/specs/2026-11-24-task-images-design.md): each comment's
        // text is listed too, so a Claude session can read Petre's comments, which no hook used to pass on; and in both,
        // every pasted image's path is made absolute (TaskService.ExpandImages), ready for a session's Read tool.
        // "claude" covers a session's `task comment` by id too (TaskComment.ByClaude, Deskbar task 3615a3f9): it is stored with
        // no session id, and listed as "you" it read to the task's own session as Petre's words.
        description = Expanded(task.Description),
        // The session's context and decisions (`task brief`, TaskItem.Brief): the text, or null for none.
        brief = task.Brief.HasValue ? task.Brief.Value.Text : null,
        thread = task.Comments.Select(c => withText(c)
            ? (object)new
            {
                id = c.Id,
                by = c.ByClaude ? "claude" : c.ByDeskbar ? "deskbar" : c.ByManager ? "manager" : "you",
                at = c.At,
                settled = c.Settled.HasValue ? (DateTimeOffset?)c.Settled.Value : null,
                asks = c.Asks ? true : (bool?)null,
                markdown = Expanded(c.Markdown),
            }
            : new
            {
                id = c.Id,
                by = c.ByClaude ? "claude" : c.ByDeskbar ? "deskbar" : c.ByManager ? "manager" : "you",
                at = c.At,
                settled = c.Settled.HasValue ? (DateTimeOffset?)c.Settled.Value : null,
                asks = c.Asks ? true : (bool?)null,
            }).ToArray(),
        quadrant = task.Quadrant.Numeral(),
        // The other people on the task (Deskbar task 6808d744, TaskItem.People), each "Full Name (login)", or null for none,
        // so a session can tell whom the task is with.
        people = task.People.Count > 0 ? task.People.Select(p => p.Full).ToArray() : null,
        order = tasks is { } service && task.IsOpen ? service.Board.PositionOf(task.Id).Map(n => (int?)n).GetValueOrDefault() : null,
        // The goal it counts toward (goals plan, Task 5), as {id, title}, or null: no link, no goal service, or a link
        // to a goal that no longer exists (which reads as no goal everywhere).
        goal = goals?.GoalOf(task).Map(g => (object?)new { id = g.Id, title = g.Title }).GetValueOrDefault(),
        // Subtasks: the parent as {id, title} (null for none, or a parent no longer on the board) and the ids of the
        // task's own subtasks, open and closed.
        parent = tasks?.Board.Family(task.Id).Bind(f => f.Parent).Map(p => (object?)new { id = p.Id, title = p.Title }).GetValueOrDefault(),
        subtasks = tasks?.Board.Tasks.Where(t => t.ParentId == task.Id).Select(t => t.Id).ToArray() ?? [],
        // A batch (TaskItem.Batch, Deskbar task efab8102): its own session builds its subtasks, which have none of their own.
        batch = task.Batch,
        // Snoozing (task 6da8d7eb): when a snoozed task comes back, or null while it is awake. `list` keeps listing a
        // snoozed task, so a session still sees the work; only the bar and the tasks panel hide it.
        snoozedUntil = task.SnoozedUntil.HasValue ? (DateTimeOffset?)task.SnoozedUntil.Value : null,
        // Pinned to the top of the Inbox (task be98c892, TaskItem.PinnedOnTop).
        pinnedOnTop = task.PinnedOnTop,
        // A priority task (Deskbar task 861bbb5a, TaskItem.Priority): its session runs past the start queue's holds.
        priority = task.Priority,
        // An evergreen task (Deskbar task 8e5b3ab2, TaskItem.Evergreen): never done, closed only from its menu.
        evergreen = task.Evergreen,
        // The pull requests its sessions opened (task e7aa49b1), as URLs, oldest first.
        pullRequests = task.PullRequests.Select(p => p.Url).ToArray(),
        // Its deploy pull requests (task 1565789d), as URLs, oldest first, and the keys of those whose end the session was told.
        deployPullRequests = task.DeployPullRequests.Select(p => p.Url).ToArray(),
        deployPullRequestsEnded = task.DeployPullRequestsEnded,
        // The keys of the merged pull requests whose deploy the task was told about (Deskbar task c5629563, DeployNotices).
        deployNoticed = task.DeployNoticed,
        // The GitHub issues and pull requests Deskbar watches for it (task 4c1efc97, TaskItem.Issues; PR comment watch),
        // oldest first, each as {url, side, closed}: side is "filed" (this end opened the issue), "picked" (this end works
        // on one another side filed), "author" (the task's own pull request, or one handed to it) or "asked" (a pull
        // request this end asked a question on).
        issues = task.Issues.Select(i => new { url = i.Link.Url, side = SideWord(i.Side), closed = i.Closed }).ToArray(),
        // The deploys reported running (task 8470d176, phase 2; `task deployed`), each as {key, at, note}, oldest first;
        // key is the pull request's owner/repo#number in lower case.
        deployed = task.Deployed.Select(d => new { key = d.Key, at = d.At, note = d.Note }).ToArray(),
        // Why its session cannot tell whether it deployed (task 485ba96b, `task deployed --unknown`), or null.
        deployUnknown = task.DeployUnknown.HasValue ? new { at = task.DeployUnknown.Value.At, reason = task.DeployUnknown.Value.Reason } : null,
        // Task links (2026-11-25-task-links-design.md): the original as {id, title} while the task is a closed duplicate
        // (status stays "closed", so a script reading status is unchanged), the ids of its duplicates, and the ids of the
        // tasks related to it either way.
        duplicateOf = tasks?.Board.DuplicateTarget(task).Map(o => (object?)new { id = o.Id, title = o.Title }).GetValueOrDefault(),
        duplicates = tasks?.Board.DuplicatesOf(task.Id).Select(t => t.Id).ToArray() ?? [],
        related = tasks?.Board.RelatedOf(task.Id).Select(t => t.Id).ToArray() ?? [],
        // Fixed by (Deskbar task 29187cc1): the task whose work fixed this one as {id, title} or null, and the ids of the
        // tasks this one's work fixes.
        fixedBy = tasks?.Board.FixedByTarget(task).Map(o => (object?)new { id = o.Id, title = o.Title }).GetValueOrDefault(),
        fixes = tasks?.Board.FixesOf(task.Id).Select(t => t.Id).ToArray() ?? [],
        // Recurring tasks (2026-11-26-recurring-tasks-design.md, task 0b78269e): the repeat as {schedule, label, model,
        // folder} (schedule is the text `task repeat` takes back, label the words the panel shows) or null, and when the
        // next run is due or null; neither is there for a task that does not repeat.
        repeat = task.Repeat.Match(r => (object?)new { schedule = r.Schedule.Text, label = r.Schedule.Label, model = r.Model, folder = r.Folder }, () => null),
        nextRun = task.NextRun.Match(n => (DateTimeOffset?)n, () => null),
        // The deploy recipe (Deskbar task 30a1e404, `task deploy-check`) as {urls, repository, setAt, state, at, evidence,
        // reason}, or null: state is live, matched or dropped; at, evidence (a match) and reason (a drop) are null while
        // live. A round session reads the reason here to tell its checker why Deskbar gave up.
        deployRecipe = task.DeployRecipe.Match(r => (object?)new
        {
            urls = r.Urls,
            repository = r.Repository,
            // The named commits (`--commit`, Deskbar-reports #144), so a session can hand the same check over again.
            commits = r.Commits,
            setAt = r.SetAt,
            state = r.State switch { DeployRecipeState.Matched => "matched", DeployRecipeState.Dropped => "dropped", _ => "live" },
            at = r.State switch { DeployRecipeState.Matched m => (DateTimeOffset?)m.At, DeployRecipeState.Dropped d => d.At, _ => null },
            evidence = r.State is DeployRecipeState.Matched matched ? matched.Evidence : null,
            reason = r.State is DeployRecipeState.Dropped dropped ? dropped.Reason : null,
        }, () => null),
    };

    // Markdown as a session reads it: image paths absolute, through the task service (as stored without one).
    string Expanded(string markdown) => tasks is { } service ? service.ExpandImages(markdown) : markdown;

    // --- subtasks -------------------------------------------------------------------------------------------------

    const string NoFamily = "This task has no parent, no subtasks and no linked tasks.";

    // The family text a session on this task reads (SessionBriefing.Family), with transcripts found by the app
    // (TaskSessionCommands.Transcript); none for a task with no parent and no subtasks.
    Maybe<string> FamilyOf(TaskService service, TaskItem task) =>
        service.Board.Family(task.Id).Map(f => SessionBriefing.Family(f, Transcript));

    // Whether a session is busy, from the latest `claude agents` list the app handed in; none without one.
    Maybe<bool> Busy(string sessionId) =>
        taskSessions is { } commands ? commands.Busy(sessionId) : Maybe<bool>.None;

    // The linked tasks' text (task links spec, SessionBriefing.Links); none for a task with no links. A related task the
    // family text already lists (a sibling split off by `task subtask` is related to its origin) is left out here, so the
    // briefing does not print it twice (TaskLinks.Beside).
    Maybe<string> LinksOf(TaskService service, TaskItem task) =>
        service.Board.Links(task.Id).Bind(l => l.Beside(service.Board.Family(task.Id))).Map(l => SessionBriefing.Links(l, Transcript));

    // The red mains that concern the task, owned by another task (Deskbar task cc516790, RedMainNotices); none when there
    // are none. So a session asked "why is main red?" learns the owner and its fix before it builds a second one.
    Maybe<string> RedMainsOf(TaskService service, TaskItem task) =>
        RedMainNotices.For(task, service.Watch, service.Board) is { Count: > 0 } notices
            ? SessionBriefing.RedMains(notices)
            : Maybe<string>.None;

    // Everything around a task a session reads: the red mains that concern it, its family, then its links; none when it
    // has none of them. What `task family` prints and the SessionStart briefing carries. The red mains come first because
    // the briefing bounds this block from its end (SessionBriefing.Start), and they are the lines a session must not miss.
    Maybe<string> AroundOf(TaskService service, TaskItem task) =>
        new[] { RedMainsOf(service, task), FamilyOf(service, task), LinksOf(service, task) }.Where(m => m.HasValue).Select(m => m.Value).ToArray() is { Length: > 0 } parts
            ? string.Join("\n", parts)
            : Maybe<string>.None;

    Maybe<string> Transcript(TaskSession session) =>
        taskSessions is { } commands ? commands.Transcript(session) : Maybe<string>.None;

    // A task's JSON with its family text added as `family` (null for none): the `task join` reply, which is what a
    // session reads when it takes a task up (SessionStart ran before it joined, so the briefing could not say it).
    // The thread's unsettled comments come with their text (Joined): see the note above Describe.
    object WithFamily(TaskService service, TaskItem task)
    {
        var json = System.Text.Json.JsonSerializer.SerializeToNode(Joined(task), Json)!.AsObject();
        json["family"] = FamilyOf(service, task).Map(text => (System.Text.Json.Nodes.JsonNode?)text).GetValueOrDefault();
        // The linked tasks (task links spec; Petre: "when working on a task, claude should examine what's related to it").
        json["linked"] = LinksOf(service, task).Map(text => (System.Text.Json.Nodes.JsonNode?)text).GetValueOrDefault();
        // The red mains another task owns (Deskbar task cc516790): a session joining mid-life never saw the SessionStart
        // briefing, so the join reply carries them too.
        json["redMains"] = RedMainsOf(service, task).Map(text => (System.Text.Json.Nodes.JsonNode?)text).GetValueOrDefault();
        // The other tasks being built in the same workspace (Deskbar task b696b252): two sessions built competing pull
        // requests on the same lines because the second never looked. Null when there are none, like the blocks above.
        json["underWay"] = SessionBriefing.UnderWay(service.Board.UnderWayBeside(task.Id)) is { Length: > 0 } underWay ? underWay : null;
        return Sealed(json, task);
    }

    // THE KEEP-WARM SEAL FOR A SESSION THAT TAKES ITS TASK UP MID-LIFE (Deskbar-reports #63, review finding 1). The
    // briefing names the seal only for a session already on its task at SessionStart; one Deskbar starts with
    // `claude --bg`, or one that joins or creates a task later, was on none then, and keep-warm reaches a live session
    // through its waiter with no new SessionStart. So the `task join` and `task new` replies carry the same line as
    // `seal`, read at the moment the session takes the task.
    static System.Text.Json.Nodes.JsonObject Sealed(System.Text.Json.Nodes.JsonObject json, TaskItem task)
    {
        // FIRST in the object: sessions often cut this reply with `head -c`.
        json.Insert(0, "answers", AnswersInReply);
        json["seal"] = SessionBriefing.SealLine(task);
        return json;
    }

    // WHERE THE ANSWER GOES, SAID AS THE TASK IS TAKEN (SessionBriefing.SayOnce). The rule sits on the SessionStart link
    // line, which a session that joins or creates its task later never reads: it posted its answer with `task comment` and
    // then wrote it again as its closing reply, so the user read it twice. The closing reply is the copy that stays.
    internal const string AnswersInReply =
        "Your replies show in this task's chat, where the user reads them. Write your answer or result once, in your closing reply, not with task comment, and run every task command before that reply.";

    // `task new`'s reply: the task's JSON as every change answers, with its seal and `answers` (Sealed).
    object Created(TaskItem task) =>
        Sealed(System.Text.Json.JsonSerializer.SerializeToNode(Describe(task), Json)!.AsObject(), task);

    // `task join <id> --session <s>`: the task's JSON with its family, as a join always answered, or, when another live
    // session already holds the task, the plain-text stand-down (Deskbar task dc117467, TaskService.JoinOrHandOver,
    // SessionBriefing.HandedOver). The task is read back after the call, so the reply shows the board as it now is.
    ControlReply JoinReply(TaskService service, string id, string session, string? folder)
    {
        // A holder counts only while it runs (TaskSessionCommands.Running); with no list read, or no Claude sessions in this
        // copy, the board's word that it is live stands.
        bool Runs(TaskSession holder) => taskSessions is not { } commands || commands.Running(holder.Id).GetValueOrDefault(true);
        var outcome = service.Board.Find(id).Bind(t => service.JoinOrHandOver(t.Id, service.NewSession(session, folder ?? ""), Runs)
            .Map((Maybe<TaskService.HandedOver> handed) => (TaskId: t.Id, Handed: handed)));
        if (outcome.IsFailure) return ControlReply.Fail(outcome.Error);
        var task = service.Board.Tasks.First(x => x.Id == outcome.Value.TaskId);
        return outcome.Value.Handed.HasValue
            ? Said(SessionBriefing.HandedOver(task, outcome.Value.Handed.Value.Holder.Id, outcome.Value.Handed.Value.Carried))
            : Success(WithFamily(service, task));
    }

    // `task parent <id> <parent-id>|none`: both ids are looked up first; the board refuses a second level.
    ControlReply TaskParent(TaskService service, string id, string parent) =>
        (parent.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)
            ? Result.Success(Maybe<Guid>.None)
            : service.Board.Find(parent).Map(p => Maybe.From(p.Id)))
        .Match(p => TaskChange(service, id, t =>
        {
            // Under a batch the task's sessions stand down (TaskItem.Batch, task efab8102); one in a turn is stopped first.
            if (p.HasValue && service.Board.Tasks.Any(b => b.Id == p.Value && b.Batch)) StopTurnsForBatch(service, [t.Id]);
            return service.SetParent(t.Id, p);
        }), ControlReply.Fail);

    // A SUBTASK'S SESSION BUSY IN A TURN WHEN IT JOINS A BATCH (TaskItem.Batch, Deskbar task efab8102; review of the branch,
    // finding 3). Standing down takes the session off the task, but a turn already running goes on to its end, free to
    // open a pull request of its own beside the batch's, which is what went wrong on 2026-11-28; the keeper only stops it
    // once idle (SessionKeeper.StoodDownStops). So each such background session's turn is stopped first, as the Stop
    // button does (Esc: the conversation stays, the session goes idle), and the keeper then stops the idle session. Called
    // before the stand-down, while the board still names the sessions. A task with nothing working, or with a session in
    // a terminal or VS Code window, which Deskbar cannot stop, is left as it is (the refusal is the Stop button's).
    void StopTurnsForBatch(TaskService service, IEnumerable<Guid> subtasks) =>
        subtasks.Select(id => service.Board.Tasks.FirstOrDefault(t => t.Id == id))
            .OfType<TaskItem>()
            .Where(t => t.IsOpen && t.Sessions.Any(s => s.IsLive))
            .ToList()
            .ForEach(t => _ = taskSessions?.StopTurn(t));

    // `task batch` on: its subtasks' running turns are stopped (StopTurnsForBatch), then their sessions stand down.
    internal Result BatchOn(TaskService service, TaskItem task)
    {
        if (!task.Batch) StopTurnsForBatch(service, service.Board.Tasks.Where(t => t.ParentId == task.Id).Select(t => t.Id));
        return service.SetBatch(task.Id, on: true);
    }

    string? WorkspaceNameOf(Maybe<Guid> id) =>
        id.Bind(w => manager.State.Workspaces.TryFirst(x => x.Id == w)).Map(w => w.Name).GetValueOrDefault();

    // --- add -----------------------------------------------------------------------------------

    sealed record TaskAddOptions(string? Title, string? Workspace, string? Bad)
    {
        // --parent: the task the note is a subtask of (subtasks spec).
        public string? Parent { get; init; }

        public bool Important { get; init; }

        public bool Urgent { get; init; }

        // --sort-out: a free task flagged to be sorted out by a session (the add boxes' "Sort it out" target).
        public bool SortOut { get; init; }

        // --on <where>: where the new task's sessions start (FiledPin, Deskbar-reports #101), as typed; checked in TaskAdd.
        public string? On { get; init; }
    }

    // One positional title, then --workspace, --important and --urgent at most once each, in any order (Ruling 37: the
    // flags a note is made with, the add box's two toggles). Any other option is refused by name (the timer build's
    // --in included), so a script written for that build fails loudly instead of losing its timer quietly.
    static TaskAddOptions ParseAddFrom(string[] args, TaskAddOptions o) => args switch
    {
        [] => o,
        ["--workspace", var w, .. var more] when o.Workspace is null => ParseAddFrom(more, o with { Workspace = w }),
        ["--important", .. var more] when !o.Important => ParseAddFrom(more, o with { Important = true }),
        ["--urgent", .. var more] when !o.Urgent => ParseAddFrom(more, o with { Urgent = true }),
        ["--parent", var p, .. var more] when o.Parent is null => ParseAddFrom(more, o with { Parent = p }),
        ["--sort-out", .. var more] when !o.SortOut => ParseAddFrom(more, o with { SortOut = true }),
        ["--on", var on, .. var more] when o.On is null => ParseAddFrom(more, o with { On = on }),
        [var option, ..] when option.StartsWith("--", StringComparison.Ordinal) => o with { Bad = $"Unexpected {option}" },
        [var title, .. var more] when o.Title is null => ParseAddFrom(more, o with { Title = title }),
        [var extra, ..] => o with { Bad = $"Unexpected '{extra}': a title with spaces needs quotes" },
    };

    // `session`: set when a session typed `task add ... --session <sid>` (SessionTask). The note is then linked as related
    // to that session's own task, as `task later` is (TaskBoard.AddNoteFrom, task fa1e6a74), and with no --workspace it
    // may go on that task's workspace (SessionWorkspace's own-task tier). Without it, `add` is the script form, no link.
    ControlReply TaskAdd(TaskService service, string[] args, string? from, string? session = null)
    {
        var o = ParseAddFrom(args, new TaskAddOptions(null, null, null));
        // --on is checked with everything else, before the service is touched; "auto" is no pin (StartOnPin).
        var pin = o.On is { } where
            ? SessionHosting.Parse(where).Map(word => word == SessionHosting.Auto ? Maybe<string>.None : Maybe.From(word))
            : Result.Success(Maybe<string>.None);
        // The title's first line is the title and the lines below it the description (TaskText, Deskbar task b329f56a).
        // With --session it is a session's task, so a long title is refused as `new`, `later` and `subtask` refuse one; the
        // script form (no session) is a person's and is not limited.
        var text = o.Title is null ? Result.Success(new TaskText("", ""))
            : session is null ? Result.Success(TaskText.Parse(o.Title))
            : TaskText.ForSession(o.Title);
        // Parse and look everything up first, so a refusal happens before the service is touched.
        var failure =
            o.Bad is { } bad ? bad
            : o.Title is null ? "A task needs a title"
            : text.IsFailure ? text.Error
            : pin.IsFailure ? pin.Error
            // The sort-out session hands the task off to a fresh session in the right repo; a pin is set there, or after.
            : o.SortOut && o.On is not null ? "--sort-out takes no --on: pin it once it is filed, with task start <id> --on <where>"
            : o.SortOut && (o.Workspace is not null || o.Parent is not null) ? "--sort-out makes a free task: it takes no --workspace or --parent"
            // A session's `task add` links the note as related to the session's own task, which a sort-out task would lose
            // (TaskService.AddSortOut makes no link), and a session filing work for later wants `task later` anyway.
            : o.SortOut && session is not null ? "--sort-out takes no --session: run task add --sort-out without it"
            // The add and its sort-out session go together (final review, I3): with no way to start the session here,
            // nothing is added, rather than a flagged task no session will ever sort out.
            : o.SortOut && taskSessions is null ? "Claude sessions are not available in this copy of Deskbar, so nothing can sort a task out"
            : null;
        if (failure is not null) return ControlReply.Fail(failure);

        // A task to be sorted out is free and flagged in one save (TaskService.AddSortOut); the session files it afterwards,
        // so the caller's own workspace is deliberately NOT looked up. Then the sort-out session starts on it, as the add
        // boxes' "Sort it out" does (SortOutStarted).
        if (o.SortOut)
            return service.AddSortOut(text.Value.Title, QuadrantOf.Flags(o.Important, o.Urgent), text.Value.Description)
                .Match(task => SortOutStarted(service, taskSessions!, task, added: true), ControlReply.Fail);

        // With --parent and no --workspace the note goes where its parent is, not to the caller's workspace (subtasks
        // spec, after the builder check): a subtask belongs with its parent. `--workspace none` still means none (final
        // review, finding 4), so the parent's workspace is looked up here rather than defaulted by the board.
        var parent = o.Parent is { } p ? service.Board.Find(p).Map(Maybe.From) : Result.Success(Maybe<TaskItem>.None);
        var quadrant = QuadrantOf.Flags(o.Important, o.Urgent);
        return parent
            .Bind(up => (up.HasValue && o.Workspace is null ? Result.Success(up.Value.WorkspaceId) : ResolveWorkspace(service, o.Workspace, from, session))
                .Bind(workspace => session is null
                    ? service.AddNote(text.Value.Title, workspace, quadrant, up.Map(t => t.Id), text.Value.Description)
                    : service.AddNoteFrom(session, text.Value.Title, workspace, quadrant, up.Map(t => t.Id), text.Value.Description)))
            .Bind(task => FiledPinned(service, task, pin.Value))
            .Match(task => Success(Describe(task)), ControlReply.Fail);
    }

    // THE SORT-OUT SESSION STARTS (final review, I3): after `task add --sort-out`, and for `task sort-out <id>`, the twin of
    // the line menu's "Sort it out" and "Sort it out again". The start answers at once (TaskSessionCommands.StartSortOut):
    // a refusal before anything launched fails the reply, which says what to run to try again; an added task stays (its
    // flag was taken back by the start's own failure path, ClaudeTaskActions.SortOutFailed). Otherwise the reply is the
    // task read back, flagged.
    ControlReply SortOutStarted(TaskService service, TaskSessionCommands commands, TaskItem task, bool added) =>
        commands.StartSortOut(task.Id).Match(
            () => Success(Describe(service.Board.Tasks.FirstOrDefault(t => t.Id == task.Id) ?? task)),
            error => ControlReply.Fail((added ? $"Added task {task.Id.ToString()[..8]}, but its sort-out session did not start: {error}. " : $"The sort-out session did not start: {error}. ")
                + $"Try again with task sort-out {task.Id.ToString()[..8]}."));

    // `task sort-out <id>`: refused, changing nothing, unless the line menu would offer the item (SortOutSession.CanSortOutAgain:
    // an open, unfinished task on no workspace with no ordinary session live on it).
    ControlReply TaskSortOut(TaskService service, TaskSessionCommands commands, string id) =>
        service.Board.Find(id)
            .Ensure(SortOutSession.CanSortOutAgain, task => task.WorkspaceId.HasValue
                ? $"Task {task.Id.ToString()[..8]} is on a workspace, so it has been filed already; use task move to move it."
                : !task.IsOpen || task.Status == TaskStatus.Done
                    ? $"Task {task.Id.ToString()[..8]} is finished, so there is nothing to sort out."
                    : $"Task {task.Id.ToString()[..8]} has a Claude session working on it, which a sort-out would take over; end it first.")
            .Match(task => SortOutStarted(service, commands, task, added: false), ControlReply.Fail);

    // `none` is a free task, a name is looked up like every other command's, and no name asks the caller (only
    // `add` has a caller to ask; `move` always names its workspace). The caller is asked the way a session's own forms
    // ask (SessionWorkspace): its VS Code window, else where the latest task in its repo went (task f905b1a7). The script
    // form of `add` carries no session, so there is no own task to ask; `add --session` does (task fa1e6a74). Refused
    // only when none answers.
    Result<Maybe<Guid>> ResolveWorkspace(TaskService service, string? workspace, string? from, string? session = null) =>
        workspace is null
            ? SessionWorkspace(service, Folder(from), Maybe.From(session)).ToResult(NoWorkspaceForTask).Map(Maybe.From)
            : workspace.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) ? Maybe<Guid>.None
            : WorkspaceNamed(workspace).Map(w => Maybe.From(w.Id));

    // --- the changes ---------------------------------------------------------------------------

    // Finds the task first, so an unknown or ambiguous id fails before anything is touched, then applies the
    // change and answers with the task read back from the board.
    ControlReply TaskChange(TaskService service, string id, Func<TaskItem, Result> change) =>
        service.Board.Find(id)
            .Bind(task => change(task).Map(() => service.Board.Tasks.First(t => t.Id == task.Id)))
            .Match(task => Success(Describe(task)), ControlReply.Fail);

    // THE MANAGER'S CLOSE ANSWERS IN ONE LINE (Deskbar task 348947a6). Every task change prints the changed task as JSON,
    // thread included: 3 to 7 KB for a finished task. On 2026-12-15 the user told the manager to close the done tasks, 89
    // of them, one `task close` each (its briefing asks for one call per task). The manager runs with --autocompact 100000,
    // so those replies filled its context again within three turns of each compaction, three times running, and Claude Code
    // stopped the turn with "Autocompact is thrashing". That turn ended with no Stop hook, so no comment waiter, and every
    // wake and page message after it sat unread in the manager's inbox for seven hours (ManagerActions.RestartIfUnclaimed is
    // the other half of the fix). The manager needs only to know the close worked, so it gets the task's short id and title.
    ControlReply ManagerClosed(TaskService service, string id) =>
        service.Board.Find(id)
            .Bind(task => ManagerSession.MayClose(task).Bind(() => service.Close(task.Id)).Map(() => task))
            .Match(task => Said($"Closed {task.Id.ToString()[..8]}: {task.Title}"), ControlReply.Fail);

    // `task comment-edit <comment-id> <markdown>`: finds the comment first, then Board.EditComment refuses one a session
    // wrote. The reply is the task the comment is on.
    ControlReply TaskCommentEdit(TaskService service, string comment, string markdown) =>
        service.Board.FindComment(comment)
            .Bind(c => service.EditComment(c.Id, markdown).Map(() => c))
            .Match(c => Success(Describe(service.Board.Tasks.First(t => t.Comments.Any(x => x.Id == c.Id)))), ControlReply.Fail);

    // `task goal <id> <goal-id>|none`, the twin of the More menu's "Goal". Both ids are looked up before anything
    // changes; the link goes through GoalService.LinkTask, the one place a task is linked, so a done or dropped goal is
    // refused there exactly as in the menu.
    ControlReply TaskGoal(TaskService service, string id, string goal) =>
        goals is not { } goalService ? ControlReply.Fail(GoalsUnavailable)
        : (goal.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)
            ? Result.Success(Maybe<Guid>.None)
            : goalService.Board.Find(goal).Map(g => Maybe.From(g.Id)))
        .Match(g => TaskChange(service, id, t => goalService.LinkTask(t.Id, g)), ControlReply.Fail);

    // The reply is the task as it was, since it is gone afterwards.
    // Only by the task's own id: an old id leads Find to the task that took the deleted one's place (TaskItem.FormerIds),
    // and a delete sent twice would then take that one too, for good.
    ControlReply TaskDelete(TaskService service, string id) =>
        service.Board.Find(id)
            .Bind(task => task.Id.ToString().StartsWith(id.Trim(), StringComparison.OrdinalIgnoreCase)
                ? Result.Success(task)
                : Result.Failure<TaskItem>($"Task {id.Trim()} is already deleted; its session's task is now {task.Id.ToString()[..8]}. Name that id to delete it."))
            .Bind(task => service.Delete(task.Id).Map(() => task))
            .Match(task => Success(Describe(task)), ControlReply.Fail);

    // --- a task's Claude sessions (Task 9) ------------------------------------------------------------------------

    ControlReply WithSessions(Func<TaskSessionCommands, ControlReply> act) =>
        taskSessions is { } commands ? act(commands) : ControlReply.Fail("Claude sessions are not available in this copy of Deskbar");

    // The folder: the one given, or the one the task's candidates leave (ClaudeStart.Folders, as the menu offers them).
    // Several or none refuse before anything starts, naming what --folder could be.
    // A closed task is refused before anything else (final review, item 12): a session started on it could not even join
    // it (a closed task takes none of a session's changes), so `claude --bg` would run for nothing.
    //
    // --model names the model of this one session (design docs/superpowers/specs/2026-11-25-session-model-pick-design.md):
    // a name `claude` could misread is refused before anything starts, and without it the session runs on the model
    // `claude-model` holds. Either way the start names a model.
    //
    // The start itself is the quiet one (task 43833985, see the header): no window, no message, a later failure in the
    // task's thread. A copy that hands in no StartQuietly falls back to Start, as SessionSubtask does.
    //
    // A TASK PETRE HELD IS REFUSED HERE, OUT LOUD (task 80d999cf). The start below is the quiet one: it answers "under way"
    // at once and says a later refusal only in the task's thread. ClaudeSessions.Start does refuse a held task (a plain
    // start is not his click), but that refusal came after this reply, so on 2026-11-30 the manager's `task start` on two
    // held tasks exited 0 with the task unchanged and nothing to say why. Refused before anything starts, the caller gets
    // the reason and the way past it (`--anyway`) with a failing exit code.
    //
    // A TASK A RUNNING SESSION ALREADY HOLDS IS REFUSED TOO (Deskbar-reports #29, Deskbar task dc117467). On 2026-12-04 a
    // session ran `task start cf33474c` at 10:18:21 and again at 10:18:32 (the same folder spelled with forward slashes),
    // the first start's session had joined at 10:18:28, and the second start set a second session to build the same
    // change. A task with a session that runs (TaskBoard.Holder, asked with the latest `claude agents` list as `join`
    // asks it) gets no second one, and the refusal names it. Two starts quicker than
    // the first session's join still both go; the second then stands down at its own join (TaskService.JoinOrHandOver).
    const string StartOnFlag = "--on";

    // The word after --on, read as TaskItem.StartOn stores it, and the words around it. "auto" clears the pin (the repo's
    // setting places the task again); "here" and "server" are kept in lower case; any other word is a machine name or a
    // label, kept as typed (placement matches it case-insensitively).
    static Result<(Maybe<string> On, string[] Others)> StartOnPin(string[] words)
    {
        var at = Array.FindIndex(words, w => w.Equals(StartOnFlag, StringComparison.OrdinalIgnoreCase));
        if (at + 1 >= words.Length) return Result.Failure<(Maybe<string>, string[])>("--on needs where: a server's machine name, a label, here or auto");
        var rest = words.Take(at).Concat(words.Skip(at + 2)).ToArray();
        return SessionHosting.Parse(words[at + 1]).Map(word => (word == SessionHosting.Auto ? Maybe<string>.None : Maybe.From(word), rest));
    }

    // `--on <where>` ON A VERB THAT FILES A TASK (Deskbar-reports #101 and #102, Deskbar task ebc77e7a): `task later`,
    // `task subtask` and `task add`. A session that knows the work must run on one machine (it needs a tool only that PC
    // has, production access) used to say so only in the description, which placement never reads, and the task went to a
    // server that could not do it. The pin is read as `task start --on` reads it (StartOnPin) and stored on the new task
    // before anything starts it (FiledPinned), so its first session already goes where it says. No --on: no pin, the
    // words as they came.
    static Result<(Maybe<string> On, string[] Others)> FiledPin(string[] words) =>
        words.Contains(StartOnFlag, StringComparer.OrdinalIgnoreCase)
            ? StartOnPin(words)
            : Result.Success((Maybe<string>.None, words));

    // The pin FiledPin read, put on the task just filed; the task as it came when there is none.
    static Result<TaskItem> FiledPinned(TaskService service, TaskItem made, Maybe<string> on) =>
        on.HasValue
            ? service.SetStartOn(made.Id, on).Map(() => service.Board.Tasks.First(t => t.Id == made.Id))
            : Result.Success(made);

    ControlReply TaskStart(TaskService service, TaskSessionCommands commands, string id, Maybe<string> given, Maybe<string> model) =>
        TaskStarted(service, commands, id, given, model).Match(task => Success(Describe(task)), ControlReply.Fail);

    // TaskStart's checks and start, answering with the task read back, so `task hand-off` (SessionHandOff) starts its repo
    // session down the very same road: closed, held by hand and held by a running session are all refused the same way.
    Result<TaskItem> TaskStarted(TaskService service, TaskSessionCommands commands, string id, Maybe<string> given, Maybe<string> model) =>
        service.Board.Find(id)
            .Ensure(task => task.IsOpen, ClosedTaskRefusal)
            // Either kind of his hold (ReserveStop.HeldByHand): one until the limits are back is his "not now" too.
            .Ensure(task => !ReserveStop.HeldByHand(task.StatusLine), task => ReserveStop.HeldStartRefusal(task.Id))
            // No session id joins here, so "" is never the holder itself. A holder counts unless the list shows its row
            // with no process (TaskSessionCommands.Running): one the list does not show yet keeps the board's word, which
            // is what refuses the second start of 2026-12-04, ten seconds after the first.
            .Bind(task => service.Board.Holder(task.Id, "", s => commands.Running(s.Id).GetValueOrDefault(true)).Match(
                holder => Result.Failure<TaskItem>(HeldBySessionRefusal(task, holder)),
                () => Result.Success(task)))
            .Bind(task => model.Match(name => ClaudeStart.Model(name).Map(Maybe.From), () => Maybe<string>.None)
                .Bind(named => given.Or(() => commands.Folders(task) is [var only] ? only : Maybe<string>.None)
                    .ToResult(FolderRefusal(commands.Folders(task)))
                    .Bind(folder => (commands.StartQuietly ?? commands.Start)(task, folder, named)))
                .Map(() => service.Board.Tasks.First(t => t.Id == task.Id)));

    // `task hand-off <workspace> --folder <path> --session <id>` (sort-out session design, step 7): the sort-out session
    // files its task and starts the session that does the work.
    //
    // ALL OR NOTHING UP TO THE START. Everything that can be refused is checked before the board changes: that the session
    // is the live sort-out session of a free task, told by its folder (TaskBoard.HandingOff, final review I1), that the
    // workspace exists (`none` is refused: a hand-off files the task somewhere), and that the folder is an absolute path
    // that exists and is not the sort-out folder itself (final review, M4: a relative path would be read against
    // Deskbar's own working directory, and the sort-out folder is where nothing is ever worked on). Any refusal exits
    // non-zero and leaves the board as it was. Then one save moves the task, clears the flag and detaches the session (TaskService.HandOff),
    // and the repo session starts through TaskStarted, the capped quiet start `task start` uses, on the default model:
    // the sort-out session runs on Sonnet, the work does not. The detach is what keeps that start from being refused as
    // held by the sort-out session, which is still running while it waits for this reply.
    //
    // A START REFUSED AFTER THE HAND-OFF (Petre's hold, a closed task, `claude` failing to launch) keeps the hand-off: the
    // task is filed where it belongs, and the failing reply says so and gives the `task start` that finishes the job. The
    // sort-out session cannot hand off again (it is detached), so the reply is its one chance to tell the user.
    ControlReply SessionHandOff(TaskService service, TaskSessionCommands commands, string session, string workspace, string path)
    {
        Func<string, bool> inSortOut = f => SortOutSession.InFolder(commands.SortOutFolder, f);
        return service.Board.HandingOff(session, inSortOut)
            .Bind(_ => ResolveWorkspace(service, workspace, null))
            .Bind(w => w.ToResult("task hand-off files the task in a workspace, and none is not one: name the workspace"))
            .Bind(w => HandOffFolder(commands, path).Map(folder => (Workspace: w, Folder: folder)))
            .Bind(to => service.HandOff(session, inSortOut, to.Workspace).Map(task => (Task: task, to.Folder)))
            .Match(handed => HandedOffReply(service, commands, handed.Task, handed.Folder, WorkspaceNameOf(handed.Task.WorkspaceId) ?? workspace),
                ControlReply.Fail);
    }

    // The folder a hand-off starts the repo session in (final review, M4), or why not: an absolute path (Path.IsPathFullyQualified,
    // so neither "repo" nor "\repo" nor "C:repo" passes), not the sort-out folder, and existing.
    Result<string> HandOffFolder(TaskSessionCommands commands, string path) =>
        (Folder(path) ?? path) is var folder && !Path.IsPathFullyQualified(folder)
            ? Result.Failure<string>($"The folder {folder} is not a full path; pass --folder with the repo's full path, such as C:\\repos\\name. Nothing was handed off.")
            : SortOutSession.InFolder(commands.SortOutFolder, folder)
                ? Result.Failure<string>("The folder is the sort-out folder itself, where no work is done; pass --folder with the repo the work belongs in. Nothing was handed off.")
            : !commands.FolderExists(folder)
                ? Result.Failure<string>($"The folder {folder} does not exist; pass --folder with the repo the work belongs in. Nothing was handed off.")
            : folder;

    // The start after a hand-off, and its reply. Both replies name the workspace as Deskbar knows it (WorkspaceNameOf),
    // not as the caller spelled it.
    //
    // A START STILL IN FLIGHT (final review, M3). A quick sort-out session can hand off while Deskbar is still finding the
    // session its own start launched (ClaudeSessions.Launch keeps the task "starting" until the list shows it). A repo
    // start asked for then is answered with that in-flight start (AlreadyStarting), which is the sort-out session itself,
    // so no repo session would ever start while the reply said one was. So with a start in flight on the task the repo
    // start is not asked for at all: the hand-off stands and the reply is the refused-start one, with the `task start`
    // that finishes the job once the sort-out session's start has been found (seconds later).
    ControlReply HandedOffReply(TaskService service, TaskSessionCommands commands, TaskItem task, string folder, string named) =>
        (commands.Starting(task.Id)
            ? Result.Failure<TaskItem>("Deskbar is still finishing the start of this sort-out session, and a start now would only get this same session back")
            : TaskStarted(service, commands, task.Id.ToString(), folder, Maybe<string>.None)).Match(
            started =>
            {
                var reply = System.Text.Json.JsonSerializer.SerializeToNode(Describe(started), Json)!.AsObject();
                reply["outcome"] = $"Handed off to {named}; a Claude session is starting in {folder}. "
                    + "This session is done with the task: end your turn.";
                return Success(reply);
            },
            error => ControlReply.Fail($"Handed off to {named}, but its session did not start: {error}. "
                + $"Start it with task start {task.Id.ToString()[..8]} --folder \"{folder}\"."));

    // The refusal of a start on a task a running session holds (TaskStart, Deskbar-reports #29): one line, naming it.
    static string HeldBySessionRefusal(TaskItem task, TaskSession holder) =>
        $"Task {task.Id.ToString()[..8]} already has a running Claude session ({holder.Id[..Math.Min(8, holder.Id.Length)]}), so no second one was started.";

    // `task start <id> --anyway` (task baf83d68): the task as `list` prints it, plus `outcome`, the sentence saying what
    // went (StartedAnywaySaid in the App): a new session starting, a waiting start launched, a session already working,
    // or a session asked to carry on and how many deliveries are ahead of it. Added 2026-11-30, when the manager's 24
    // starts all answered with the bare task and the board showed most of them ended for minutes while they were queued.
    // A closed task is refused before the App is asked.
    ControlReply TaskStartAnyway(TaskService service, TaskSessionCommands commands, string id, Maybe<string> folder) =>
        service.Board.Find(id)
            .Ensure(task => task.IsOpen, ClosedTaskRefusal)
            .Bind(task => commands.StartAnyway(task, folder).Map(said => (task.Id, Said: said)))
            .Match(went =>
            {
                var reply = System.Text.Json.JsonSerializer.SerializeToNode(Describe(service.Board.Tasks.First(t => t.Id == went.Id)), Json)!.AsObject();
                reply["outcome"] = went.Said;
                return Success(reply);
            }, ControlReply.Fail);

    // `task repeat` in both forms (recurring tasks spec, task 0b78269e): the id form above and the session's own form in
    // RemoteControl.ClaudeHook.cs. The words are `<schedule>|off [--model <m>] [--folder <p>]` (TaskRepeats.ParseRequest),
    // and EVERYTHING is parsed and looked up before the service is called, so a refusal changes nothing: the schedule,
    // the model's name, the task, the folder and that it exists. The folder is stored as its repo (ClaudeStart.RepoOf),
    // because a worktree is deleted after its merge and the repeat outlives it; the model defaults to
    // TaskRepeat.DefaultModel. `defaultFolder` answers when --folder is not given (the id form: the task's one
    // candidate; the session form: the repo it was started in). `off` clears the repeat (TaskService.ClearRepeat decides
    // what that means between runs). The reply is the task as `list` prints it, with `repeat` and `nextRun`.
    ControlReply TaskRepeatReply(TaskService service, Result<TaskItem> found, string[] words,
        Func<TaskItem, Result<string>> defaultFolder, Func<string, bool> folderExists) =>
        TaskRepeats.ParseRequest(words)
            .Bind(request => found.Bind(task => ApplyRepeat(service, task, request, defaultFolder, folderExists).Map(() => task.Id)))
            .Match(id => Success(Describe(service.Board.Tasks.First(t => t.Id == id))), ControlReply.Fail);

    // The one service call of `task repeat`, after everything else is known to be fine (see TaskRepeatReply).
    //
    // CHANGING A REPEAT KEEPS WHAT WAS NOT SAID (task 0b78269e, final review, item 4). When the task already repeats, a
    // call without --model keeps the current repeat's model, and one without --folder keeps the current repeat's folder
    // while that folder exists. Only a first repeat, or a folder that has gone (what FolderGoneQuestion asks about), falls
    // back to TaskRepeat.DefaultModel and `defaultFolder`. Before, every change of schedule silently reset both. The
    // menu's Repeat (TasksBoard.SetRepeat in the App) follows the same rule.
    Result ApplyRepeat(TaskService service, TaskItem task, RepeatRequest request, Func<TaskItem, Result<string>> defaultFolder, Func<string, bool> folderExists) =>
        request is RepeatRequest.Set set
            ? set.Folder.Match(f => Result.Success(Folder(f) ?? f),
                    () => task.Repeat.Map(r => r.Folder).Where(folderExists).Match(Result.Success, () => defaultFolder(task)))
                .Map(ClaudeStart.RepoOf)
                .Ensure(folderExists, "That folder does not exist; pass --folder <path> with a folder that does")
                .Bind(folder => service.SetRepeat(task.Id, new TaskRepeat(set.Schedule,
                    set.Model.Or(() => task.Repeat.Map(r => r.Model)).GetValueOrDefault(TaskRepeat.DefaultModel), folder)))
            : service.ClearRepeat(task.Id);

    // `task open <id> --new-workspace`, the flag on either side of the id (Deskbar task fdbc8832).
    ControlReply TaskInNewWorkspace(TaskService service, string id) =>
        TaskChange(service, id, task => openTaskInNewWorkspace is { } open ? open(task) : Result.Failure(TaskWindowUnavailable));

    /// <summary>Why `task new-from` refuses in a copy of Deskbar with no task windows (no openThreadTask handed in).</summary>
    public const string NewFromUnavailable = "Making a task from a GitHub thread is not available in this copy of Deskbar";

    /// <summary>Why `task open` refuses in a copy of Deskbar with no task windows (no openTaskWindow handed in).</summary>
    public const string TaskWindowUnavailable = "Task windows are not available in this copy of Deskbar";

    /// <summary>
    /// Why `task new-from` refuses in a copy of Deskbar whose button task maker is not built yet (App.OpenThreadTask).
    /// A link client that reads it waits and asks again (TaskLinkCommandLine.Settled), as for <see cref="TaskWindowUnavailable"/>.
    /// </summary>
    public const string StillStartingUp = "Deskbar is still starting up";

    // A TASK SESSION NEVER TURNS ON REMOTE CONTROL BY ITSELF (Deskbar task 52d178d2, Petre: "why are some sessions
    // randomly popping up and adding remote control to themselves?"). Task sessions start with it held off
    // (ClaudeStart.RemoteControlOff) so that only the manager shows up in the Claude app. Since task c1c2d155 the pipe's
    // `task remote-control` turns it on, and the help lists it, so a session that wanted it could call it on itself. One
    // did, measured on IT-PC094 on 2026-12-20: the session on "Remind me through Claude Duet" (caaef559) wanted to message
    // Duet's cloud inbox, read in Claude Code's own ListAgents text that a cloud session "can message a computer back
    // only while Remote Control is connected there", and ran `task remote-control <its task> <its own session>`. It then
    // appeared in the Claude app's session list, and its job's state.json gained a bridgeSessionId. It was the only task
    // session with a bridge on that server; the other two were managers, started with the flag.
    // So the pipe refuses a caller that is a Claude session (the client adds --caller-session from CLAUDE_CODE_SESSION_ID,
    // and a hosted session's call carries it too, HostedCallRunner), the manager and its assistants excepted: they act
    // on what the user tells them. The Phone button in the task window does not go through the pipe and is untouched, and
    // a command typed outside a session (a terminal, a script) carries no caller and still works.
    /// <summary>What a Claude session other than the manager is told when it calls `task remote-control`.</summary>
    public const string SessionRemoteControlRefusal =
        "Remote Control is turned on by the user, not by a session: the Phone button on the session's line in the task window. "
        + "If your work needs it, ask the user with task ask and say why.";

    /// <summary>Why Claude is not started on a closed task, said by `task start` and by the menu (ClaudeTaskActions).</summary>
    public const string ClosedTaskRefusal = "The task is closed. Reopen it to start Claude on it.";

    /// <summary>Why `task start` (and Start anyway, ClaudeTaskActions) needs --folder: none known, or several.</summary>
    public static string FolderRefusal(IReadOnlyList<string> folders) =>
        folders.Count == 0
            ? "No folder is known for this task; pass --folder <path>"
            : $"Several folders could be meant: {string.Join("; ", folders)}. Pass --folder <path>";

    // The session by its full id or any unique start of it (its eight-character short id is what `claude agents`
    // shows), among the task's own sessions only.
    ControlReply TaskOpenSession(TaskService service, TaskSessionCommands commands, string id, string session) =>
        TaskSessionStep(service, id, session, commands.OpenSession);

    // One of the task's sessions, named by its full id or a prefix of it (the short id), handed to `step` with the task:
    // open-session, compact-session and clear-session (task 3cd6deba).
    // `task end-sessions <id> [<session>]` (Deskbar-reports #32): the task as every task verb answers, plus `outcome`, the
    // sentence saying how many ends were started (as `task start --anyway` carries its own). Each end's own outcome lands
    // in the task's thread once Claude's process is gone, a few seconds on, so the reply cannot say it.
    ControlReply TaskEndSessions(TaskService service, TaskSessionCommands commands, string id, Maybe<string> session) =>
        service.Board.Find(id)
            .Bind(task => commands.EndSessions(task, session).Map(count => (task.Id, Count: count)))
            .Match(went =>
            {
                var reply = System.Text.Json.JsonSerializer.SerializeToNode(Describe(service.Board.Tasks.First(t => t.Id == went.Id)), Json)!.AsObject();
                reply["outcome"] = $"Ending {went.Count} session{(went.Count == 1 ? "" : "s")} of the task; each outcome lands in its thread.";
                return Success(reply);
            }, ControlReply.Fail);

    // `task restart <id> --on <where>` (server-first placement PR 3b): the task as every task verb answers, plus `outcome`,
    // the sentence saying the move began. Its end (resumed on the target, or why not) lands in the task's thread.
    //
    // With RestartOnChecked set (the app), the answer waits for the move's own checks (Deskbar-reports #88), so a refusal
    // found there (no transcript, work not on origin, a folder the server cannot take) is a failure with exit 1, not a
    // "Restarting" with exit 0 and the refusal only in the thread. The wait is a ControlReply.Later, which the pipe answers
    // with a ticket the caller polls (LaterReplies). A refusal known at once (a turn under way, an unknown target) is
    // answered at once; the reply's own answer, for a caller that cannot poll, says the move began.
    ControlReply TaskRestart(TaskService service, TaskSessionCommands commands, string id, string where) =>
        service.Board.Find(id).Match(
            task => commands.RestartOnChecked is { } checkedRestart
                ? checkedRestart(task, where) is var outcome && outcome.IsCompletedSuccessfully
                    ? RestartReply(service, task.Id, outcome.Result)
                    : RestartReply(service, task.Id, Result.Success("Restarting the session; the steps land in the task's thread."))
                        with { Later = RestartAnswered(service, task.Id, outcome) }
                : RestartReply(service, task.Id, commands.RestartOn(task, where)),
            ControlReply.Fail);

    // Whether the caller of `task restart <id>` is the session the restart would move (SessionMove.SessionOf): the session
    // moving itself. The caller is the --session it typed, else its `--caller-session` (CLAUDE_CODE_SESSION_ID, which the
    // client adds; for a hosted session's call the client's HostedCallRunner adds it). Deskbar-reports #108.
    static bool OwnSession(TaskService service, string id, string? caller) =>
        caller is { Length: > 0 }
        && service.Board.Find(id).Match(
            task => SessionMove.SessionOf(task).Map(s => string.Equals(s.Id, caller, StringComparison.OrdinalIgnoreCase)).GetValueOrDefault(false),
            _ => false);

    // `task restart --after-turn`: the move at once when the session is not in a turn, otherwise queued for the turn's end.
    ControlReply TaskRestartAfterTurn(TaskService service, TaskSessionCommands commands, string id, string where) =>
        service.Board.Find(id).Match(task => RestartReply(service, task.Id, commands.RestartAfterTurn(task, where)), ControlReply.Fail);

    // Awaited without ConfigureAwait(false) on purpose: it starts on the UI thread (Execute runs there), so RestartReply
    // reads the board there too.
    async Task<ControlReply> RestartAnswered(TaskService service, Guid id, Task<Result<string>> outcome) =>
        RestartReply(service, id, await outcome);

    // The task as every task verb answers, plus `outcome`; or the refusal. A task removed while the checks ran (review of
    // the #88 fix) answers the outcome alone rather than throwing.
    ControlReply RestartReply(TaskService service, Guid id, Result<string> outcome) =>
        outcome.Match(went => service.Board.Tasks.TryFirst(t => t.Id == id).Match(task =>
        {
            var reply = System.Text.Json.JsonSerializer.SerializeToNode(Describe(task), Json)!.AsObject();
            reply["outcome"] = went;
            return Success(reply);
        }, () => new ControlReply(ControlReply.Ok, went)), ControlReply.Fail);

    ControlReply TaskSessionStep(TaskService service, string id, string session, Func<TaskItem, string, Result> step) =>
        TaskChange(service, id, task => task.Sessions
            .Where(s => s.Id.StartsWith(session.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList() switch
            {
                [var one] when session.Trim().Length > 0 => step(task, one.Id),
                [] or [_] => Result.Failure($"The task has no session {session}"),
                _ => Result.Failure($"{session} names several of the task's sessions; give more of its id"),
            });
}

/// <summary>
/// What `task go`, `task start` and `task open-session` ask of the app (Task 9; RemoteControl.Tasks.cs): go to a task
/// (its workspace, then its session's window), the folders a new session could start in (ClaudeStart.Folders over the
/// task's workspace), start a session in a folder, and open one of the task's sessions by its full id. The app answers
/// with ClaudeTaskActions; each returns at once and reports a later failure in the task's thread.
/// </summary>
public sealed record TaskSessionCommands(
    Func<TaskItem, Result> Go,
    Func<TaskItem, IReadOnlyList<string>> Folders,
    Func<TaskItem, string, Maybe<string>, Result> Start,
    Func<TaskItem, string, Result> OpenSession)
{
    /// <summary>
    /// Where a session's transcript file is, when the app finds one (ClaudeSessions.TranscriptOf), for the family text a
    /// session on a subtask reads (subtasks spec). An init property so every construction that predates it still
    /// compiles; the default finds none, and the family text then lists sessions without a transcript.
    /// </summary>
    public Func<TaskSession, Maybe<string>> Transcript { get; init; } = _ => Maybe<string>.None;

    /// <summary>
    /// A session's busy flag from the latest `claude agents` list, for `task overview` to tell working from idle (the
    /// manager session design). None when the session is not in the list. An init property for the same reason as
    /// Transcript; the default knows nothing, so every live session reads as idle.
    /// </summary>
    public Func<string, Maybe<bool>> Busy { get; init; } = _ => Maybe<bool>.None;

    /// <summary>
    /// Whether a session runs by the latest `claude agents` list (false for a row with no process; ClaudeTaskActions.Running),
    /// for `task join` and `task start` to tell a task's real holder from a session the board only remembers as live
    /// (Deskbar task dc117467). None for a session the list does not show, or with no list: the board's word stands then. An init property for the same reason as Transcript.
    /// </summary>
    public Func<string, Maybe<bool>> Running { get; init; } = _ => Maybe<bool>.None;

    /// <summary>
    /// The manager session's folder (ManagerSession.FolderIn), which tells a call from the manager by its `--from`. An init
    /// property for the same reason as Transcript; "" means no manager, and matches no caller.
    /// </summary>
    public string ManagerFolder { get; init; } = "";

    /// <summary>
    /// The conversation a Claude Code background job runs now, by the job's folder (ClaudeJobFile): after a /clear its id is
    /// not the one the folder is named after (RemoteControl.HookIn, Deskbar task a550456f). An init property for the same
    /// reason as Transcript; the default knows no job.
    /// </summary>
    public Func<string, Maybe<string>> JobConversation { get; init; } = _ => Maybe<string>.None;

    /// <summary>
    /// The sort-out session's folder (SortOutSession.FolderIn; final review, I1): the identity of a sort-out session, so
    /// `task hand-off` is allowed only for a session whose recorded folder is this one, and a session coming back here on a
    /// free task is briefed as the sort-out session even after its flag was cleared. An init property for the same reason
    /// as Transcript; "" means no sort-out folder, and matches no session (SortOutSession.InFolder).
    /// </summary>
    public string SortOutFolder { get; init; } = "";

    /// <summary>
    /// Starts the sort-out session on a task (the App's ClaudeTaskActions.StartSortOut; final review, I3): what `task add
    /// --sort-out` does after the add and what `task sort-out &lt;id&gt;` does, the twins of the add boxes' "Sort it out"
    /// and the line menu's "Sort it out (again)". Answers at once: a refusal before anything launched (Claude sessions off,
    /// a closed task), else success, and a later failure is written to the task's thread by the start itself. The default
    /// starts nothing.
    /// </summary>
    public Func<Guid, Result> StartSortOut { get; init; } = _ => Result.Failure("Sort-out sessions cannot be started in this copy of Deskbar");

    /// <summary>
    /// Whether a start of the task is in flight (ClaudeSessions.Starting: asked for, its session not yet found). Read by
    /// `task hand-off` (final review, M3): a repo start asked for while the sort-out session's own start is still being
    /// found would be answered with that same sort-out session, so the hand-off says so instead. The default knows none.
    /// </summary>
    public Func<Guid, bool> Starting { get; init; } = _ => false;

    /// <summary>
    /// Whether a session's folder (already normalised) is a throwaway one, a temp folder or a Claude job's tmp folder
    /// (ThrowawayFolder, task 98a6378a): such a session is offered no task and never adopted. An init property for the
    /// same reason as Transcript; the default leaves every folder alone, so a test's own temp folders keep behaving as
    /// before, and the app hands in the real temp and profile folders.
    /// </summary>
    public Func<string?, bool> Throwaway { get; init; } = _ => false;

    /// <summary>
    /// A call of a session this PC runs for a task on the paired PC (remote sessions step 4, RemoteHosting.Hosted in the
    /// app, plan docs/superpowers/plans/2026-12-10-remote-sessions-step4.md): None for every session this PC does not host,
    /// so the call runs here as always. For a hosted one, the answer the session gets now: Pending with a ticket while the
    /// call goes to the paired PC, or the answer it gets when the call cannot go. Hosted is decided by session id or short
    /// id, never by folder alone; the folder (normalised, or null) only holds a hook that came while a start was launching
    /// in it, until the launch names its session. Called on the UI thread for every hook, so it must answer at once and
    /// never wait for the link. An init property for the same reason as Transcript; the default hosts nothing.
    /// </summary>
    public Func<HostedCaller, Maybe<ControlReply>> Hosted { get; init; } = _ => Maybe<ControlReply>.None;

    /// <summary>
    /// `proxy-wait <ticket>`: the answer to a hosted call once the paired PC gave it, Pending while it is still due
    /// (HostedCalls.Poll). The default knows no ticket.
    /// </summary>
    public Func<string, ControlReply> ProxyWait { get; init; } = _ => HostedCalls.ForPoll(HostedCalls.Unknown);

    /// <summary>
    /// On the server (plan docs/superpowers/plans/2026-12-11-hosted-permission-cards.md): whether this PC runs the session
    /// with this id for the paired client and relays its permission questions there (RemoteHosting.RelaysQuestions: the
    /// session is on a hosted record, and the client listed the feature at its last connection). The default relays none.
    /// </summary>
    public Func<string, bool> RelaysQuestions { get; init; } = _ => false;

    /// <summary>
    /// The sessions this PC runs for the paired client, as its own Deskbar shows them (`remote hosted`; RemoteHosting.View,
    /// Deskbar task ee0bf0c4). Empty in a process that hosts nothing.
    /// </summary>
    public Func<HostedView> HostedSessions { get; init; } = () => HostedView.Empty;

    /// <summary>
    /// On the client: whether the server a hosted session runs on relays its permission questions now (connected, listing
    /// the feature, its rows saying its permission card is in effect), so a dialog's question may lead to the page
    /// (CardDraws). The default: none, every hosted dialog leads to the terminal.
    /// </summary>
    public Func<string, bool> CardsRelayed { get; init; } = _ => false;

    /// <summary>
    /// On the client: whether a hosted session's card may still be on its way, because its server relays cards but no set
    /// from it has been applied on the current connection yet (R4). While true the session counts as carded (HasCard), so a
    /// page-led question is not reworded to the terminal before the copies come back. The default: never.
    /// </summary>
    public Func<string, bool> CardsUnsettled { get; init; } = _ => false;

    /// <summary>
    /// `task manager`, the bar's Manager button's twin (ManagerActions.Open in the app): opens today's manager session,
    /// attaching to it, resuming it or starting it. Answers at once; a later failure is told in a message. An init
    /// property for the same reason as Transcript; the default refuses.
    /// </summary>
    public Func<Result> Manager { get; init; } = () => Result.Failure("The manager is not available");

    /// <summary>`task manager compact` (task 3cd6deba), the manager page's Compact (ManagerActions.Compact). The default refuses.</summary>
    public Func<Result> CompactManager { get; init; } = () => Result.Failure("The manager is not available");

    /// <summary>`task manager clear` (task 3cd6deba), the manager page's Clear (ManagerActions.Clear). The default refuses.</summary>
    public Func<Result> ClearManager { get; init; } = () => Result.Failure("The manager is not available");

    /// <summary>`task manager inspect` (task 9a61011a), the manager page's Inspect (ManagerActions.Inspect). The default refuses.</summary>
    public Func<Result> InspectManager { get; init; } = () => Result.Failure("The manager is not available");

    /// <summary>
    /// `task manager undock [project]` (Deskbar task 1aae707f), the assistant page's Undock: the page in a window of its own
    /// (TasksBoard.UndockAssistant). None: the assistant the dock shows. The default refuses.
    /// </summary>
    public Func<Maybe<Guid>, Result> UndockManager { get; init; } = _ => Result.Failure("The manager is not available");

    /// <summary>`task manager dock [project]`, an undocked page's Dock (TasksBoard.DockAssistant). The default refuses.</summary>
    public Func<Maybe<Guid>, Result> DockManager { get; init; } = _ => Result.Failure("The manager is not available");

    /// <summary>
    /// `task compact-session &lt;id&gt; &lt;session&gt;` (task 3cd6deba), a session line's Compact
    /// (ClaudeTaskActions.CompactSession): /compact on that session. The default refuses.
    /// </summary>
    public Func<TaskItem, string, Result> CompactSession { get; init; } = (_, _) => Result.Failure("Claude sessions cannot be compacted in this copy of Deskbar");

    /// <summary>
    /// `task clear-session &lt;id&gt; &lt;session&gt;` (task 3cd6deba), a session line's Clear
    /// (ClaudeTaskActions.ClearSession): a fresh session on the task in that session's folder. The default refuses.
    /// </summary>
    public Func<TaskItem, string, Result> ClearSession { get; init; } = (_, _) => Result.Failure("Claude sessions cannot be cleared in this copy of Deskbar");

    /// <summary>
    /// `task remote-control &lt;id&gt; [session]` (Deskbar task c1c2d155), a session line's Phone
    /// (ClaudeTaskActions.RemoteControlOf): Remote Control on in that session, or the task's latest live one. The default refuses.
    /// </summary>
    public Func<TaskItem, Maybe<string>, Result> RemoteControlOn { get; init; } =
        (_, _) => Result.Failure("Remote Control cannot be turned on in this copy of Deskbar");

    /// <summary>
    /// `task close <id> --stop-claude` (task 37cd7081): closes a task Claude is still working on and stops its background
    /// sessions, as the ticks' "Stop Claude and close" does (ClaudeTaskActions.StopAndClose). An init property for the same
    /// reason as Transcript; the default refuses, so a copy without it never closes under a running session.
    /// </summary>
    public Func<TaskItem, Result> StopAndClose { get; init; } = _ => Result.Failure("Claude sessions cannot be stopped in this copy of Deskbar");

    /// <summary>
    /// `task stop-claude <id>` (task e58a63c4), the Stop button's twin: ends the turn the task's background sessions are on
    /// and leaves them idle, as Esc does in a terminal (ClaudeTaskActions.StopTurn). The task stays open. An init property
    /// for the same reason as Transcript; the default refuses.
    /// </summary>
    public Func<TaskItem, Result> StopTurn { get; init; } = _ => Result.Failure("Claude sessions cannot be stopped in this copy of Deskbar");

    /// <summary>
    /// `task mode &lt;id&gt; &lt;mode&gt;` (task 423db406), the twin of the mode menu under a task page's comment box: switches
    /// the task's running background session to the permission mode, as Shift+Tab does (ClaudeTaskActions.SwitchModeOf). The
    /// switch itself lands later; a failure says why in the task's thread. The default refuses.
    /// </summary>
    public Func<TaskItem, SessionMode, Result> SwitchMode { get; init; } =
        (_, _) => Result.Failure("Claude sessions cannot be switched in this copy of Deskbar");

    /// <summary>
    /// `task model &lt;id&gt; &lt;model&gt;` (task 86347515), the twin of the model menu under a task page's comment box: puts the
    /// task's running session on the newest model of that family, that session only (ClaudeTaskActions.SwitchModelOf). The
    /// switch itself lands later; a failure says why in the task's thread. The default refuses.
    /// </summary>
    public Func<TaskItem, ModelChoice, Result> SwitchModel { get; init; } =
        (_, _) => Result.Failure("Claude sessions cannot be switched in this copy of Deskbar");

    /// <summary>
    /// `task end-sessions &lt;id&gt; [&lt;session&gt;]` (Deskbar-reports #32), the twin of a session line's End and of the
    /// menus' "End all sessions (N)" (ClaudeTaskActions.EndSessions): ends every session of the task that may still run, or
    /// the one named (full or short id), its Claude process included, and marks it ended by the user. The answer is how many
    /// ends were started; each one's outcome lands in the task's thread. The default refuses.
    /// </summary>
    public Func<TaskItem, Maybe<string>, Result<int>> EndSessions { get; init; } =
        (_, _) => Result.Failure<int>("Claude sessions cannot be ended in this copy of Deskbar");

    /// <summary>
    /// What `task health` answers from (Deskbar-reports #37, ClaudeSessions.Health): <c>Polled</c> is what Deskbar knows
    /// already, at once; <c>Fresh</c> reads Claude Code's list and looks at the claude processes now, which takes a moment.
    /// Null: the command refuses.
    /// </summary>
    public (Func<HealthFacts> Polled, Func<Task<HealthFacts>> Fresh)? Health { get; init; }

    /// <summary>
    /// `task restart &lt;id&gt; --on &lt;machine|here&gt;` (server-first placement PR 3b), the twin of the task menus' "Restart
    /// on": the task's latest session moves to that machine with its transcript and resumes there (the app's SessionMover).
    /// Answers at once: a refusal before anything stopped (work not pushed, a turn under way, the target not connected), or
    /// the sentence saying the move began; the rest lands in the task's thread. The default refuses.
    /// </summary>
    public Func<TaskItem, string, Result<string>> RestartOn { get; init; } =
        (_, _) => Result.Failure<string>("Sessions cannot be moved to another machine in this copy of Deskbar");

    /// <summary>
    /// `task restart` as the command line runs it (Deskbar-reports #88): RestartOn, but answered once the move's own checks
    /// have passed or refused (the app's SessionMover.RestartChecked). Null: the command answers with RestartOn at once.
    /// </summary>
    public Func<TaskItem, string, Task<Result<string>>>? RestartOnChecked { get; init; }

    /// <summary>
    /// `task restart &lt;id&gt; --on &lt;where&gt; --after-turn` (Deskbar task baf4e710): RestartOn, except that a session
    /// in a turn is not refused: the move is queued and made once its turn ends (the app's SessionMover.RestartAfterTurn).
    /// It is how a session on a server moves itself to the PC its task needs. The default refuses.
    /// </summary>
    public Func<TaskItem, string, Result<string>> RestartAfterTurn { get; init; } =
        (_, _) => Result.Failure<string>("Sessions cannot be moved to another machine in this copy of Deskbar");

    /// <summary>
    /// `task start &lt;id&gt; --anyway` (task baf83d68, ClaudeTaskActions.StartAnyway): the task starts or resumes now, past
    /// the usage pace, the reserve, the alarm's hold and a hold of the user's own. The folder is the one `--folder` gave, for
    /// a task with no session to bring back and several folders (task 80d999cf). The answer is the sentence saying what
    /// went, which the reply carries as `outcome`. The default refuses.
    /// </summary>
    public Func<TaskItem, Maybe<string>, Result<string>> StartAnyway { get; init; } = (_, _) => Result.Failure<string>("Claude sessions cannot be started anyway in this copy of Deskbar");

    /// <summary>
    /// `task hold &lt;id&gt;` (task baf83d68, ClaudeTaskActions.Hold): the task's session is stopped and held until it is
    /// started again (`task start &lt;id&gt; --anyway`) or the user comments on it. The default refuses.
    /// </summary>
    public Func<TaskItem, bool, Result> Hold { get; init; } = (_, _) => Result.Failure("Claude sessions cannot be held in this copy of Deskbar");

    /// <summary>
    /// A start nobody clicked for: a session's `task subtask` starting the subtask's own session (task fa056b2f,
    /// RemoteControl.SessionSubtask), and `task start` itself (task 43833985, RemoteControl.TaskStart). The app opens no window on it and shows no message; a later failure goes to the
    /// task's thread only (ClaudeTaskActions.Start, quiet). An init property for the same reason as Transcript; the
    /// default is <see cref="Start"/> itself, so a copy that does not set it still starts the session.
    /// </summary>
    public Func<TaskItem, string, Maybe<string>, Result>? StartQuietly { get; init; }

    /// <summary>
    /// Whether a folder exists on this machine, for `task repeat` (recurring tasks spec, task 0b78269e): a repeat
    /// starts a session there every time it fires, so a folder that is not there is refused when the repeat is set,
    /// not discovered by a run that fails each hour. The App hands in <c>Directory.Exists</c>. An init property for the
    /// same reason as Transcript; the default accepts every folder, so a copy or a test that sets none is not blocked.
    /// </summary>
    public Func<string, bool> FolderExists { get; init; } = _ => true;

    /// <summary>
    /// Whether the manager's terminal window is the window in front right now (ManagerSession.IsWindow on the foreground
    /// window, in the app). Read when the manager's turn ends (task 2c5de076, ManagerQuestion.AfterStop): a reply the user
    /// watched being written in that window needs no line asking them to come and read it. An init property for the same
    /// reason as Transcript; the default says no, so every reply to the user gets its line.
    /// </summary>
    // Step 2 of the project assistant design: asked for one assistant, by its project (none for the single manager), so
    // one assistant's window or page in front does not mark another's answer read (review finding).
    public Func<Maybe<Guid>, bool> ManagerInFront { get; init; } = _ => false;

    /// <summary>
    /// The task whose page is open in the tasks panel's Inbox right now (TasksBoard.OpenInboxPage in the app), none while
    /// the panel is closed or shows a list. Read when the user's message reaches the manager (task fcdf47f1,
    /// ManagerSession.OpenTaskLine), so "the current task" in it can be told. An init property for the same reason as
    /// Transcript; the default says none is open, and the manager then hears nothing about one.
    /// </summary>
    public Func<Maybe<Guid>> InboxPage { get; init; } = () => Maybe<Guid>.None;

    /// <summary>
    /// Where the hooks learn that a keep-warm round is under way and tell its reply (task c7626c04, KeepWarmDesk), shared
    /// with ClaudeSessions, which makes the rounds. An init property for the same reason as Transcript; none (a copy or a
    /// test without it) makes every hook behave as before and `keep-warm status` lists nothing.
    /// </summary>
    public Deskbar.Core.Tasks.KeepWarmDesk? KeepWarm { get; init; }

    /// <summary>
    /// The usage investigator's folder (UsageInvestigator.FolderIn), which tells its SessionStart hook from a task session's
    /// (step 2 of docs/superpowers/specs/2026-11-29-usage-watch-design.md): it gets its session id in one line instead of
    /// the offer to join a task. An init property for the same reason as Transcript; "" means none, and matches no folder.
    /// </summary>
    public string InvestigatorFolder { get; init; } = "";

    /// <summary>
    /// `usage investigate [<note>]`, a usage trip by hand (UsageInvestigationActions.Investigate in the app): decides by the
    /// cooldown, answers at once with what it decided, and does the slow half (the transcripts, the digest, the start) off
    /// the pipe's thread. An init property for the same reason as Transcript; the default refuses.
    /// </summary>
    public Func<string, Result<string>> UsageInvestigate { get; init; } = _ => Result.Failure<string>("The usage investigator is not available in this copy of Deskbar");

    /// <summary>
    /// `usage audit [previous | <from> <to>] [--explain]`, the usage audit button's twin (UsageAuditActions.Audit in the app):
    /// the range's words (the --explain flag taken out) and whether to start the explainer after. Answers at once with the
    /// task the audit goes on; the transcripts are read and the table written off the pipe's thread. An init property for
    /// the same reason as Transcript; the default refuses.
    /// </summary>
    public Func<IReadOnlyList<string>, bool, Result<string>> UsageAudit { get; init; } = (_, _) => Result.Failure<string>("The usage audit is not available in this copy of Deskbar");

    /// <summary>
    /// The memory investigator's folder (MemoryInvestigator.FolderIn), which tells its SessionStart hook from a task
    /// session's and gates `memory stop` and `memory alert` (spec section 3 of
    /// docs/superpowers/specs/2026-12-05-memory-investigator-design.md), as <see cref="InvestigatorFolder"/> does for the usage
    /// investigator. An init property for the same reason as Transcript; "" means none, and matches no folder.
    /// </summary>
    public string MemoryInvestigatorFolder { get; init; } = "";

    /// <summary>
    /// `memory investigate [<note>]`, a memory trip by hand (the app's memory investigation actions, Task 6): decides by the
    /// cooldown, answers at once with what it decided, and does the slow half off the pipe's thread. An init property for
    /// the same reason as Transcript; the default refuses.
    /// </summary>
    public Func<string, Result<string>> MemoryInvestigate { get; init; } = _ => Result.Failure<string>("The memory investigator is not available in this copy of Deskbar");

    /// <summary>
    /// `memory processes [<pid>|<name>]`: the memory snapshot taken fresh (MemorySnapshot) for "", else a closer look at that
    /// process or program (ProcessLook), as the text the investigator reads. An init property for the same reason as Transcript; the default refuses.
    /// </summary>
    public Func<string, Result<string>> MemoryProcesses { get; init; } = _ => Result.Failure<string>("The memory investigator is not available in this copy of Deskbar");

    /// <summary>
    /// `memory stop <pid> [--approved] --session <id>`: the process id, whether `--approved` was given, and the caller's
    /// session id. RemoteControl has already checked the caller's folder and that the session is the open memory
    /// investigation's; the app runs the stop guard (MemoryStops.Check, which reads the user's approval from the task's
    /// thread) and ends the tree. An init property for the same reason as Transcript; the default refuses.
    /// </summary>
    public Func<int, bool, string, Result<string>> MemoryStop { get; init; } = (_, _, _) => Result.Failure<string>("The memory investigator is not available in this copy of Deskbar");

    /// <summary>
    /// Wakes today's manager with an investigator alert's text and the wake's reason (WakeReason.UsageAlert or MemoryAlert, so
    /// the usage log files each under its own name; ManagerWakes.UsageAlert, ManagerActions.Alert in the app), at the next
    /// sessions poll and outside the event wakes' gap. Fails when there is no manager today, and then RemoteControl marks the
    /// investigation's task urgent instead; nothing starts a manager for an alert. An init property for the same reason as
    /// Transcript; the default has no manager.
    /// </summary>
    public Func<string, WakeReason, Result> ManagerAlert { get; init; } = (_, _) => Result.Failure("there is no manager session today");

    /// <summary>
    /// The usage alarm's latest check (UsageAlarm.Check, ClaudeSessions.AlarmChecks in the app; step 1 of
    /// docs/superpowers/specs/2026-11-29-usage-watch-design.md, section 2): every signal's value and threshold, empty before
    /// the first 30-second sum after a start. Read when `usage-alarm` arrives. An init property for the same reason as
    /// Transcript; the default has no checks.
    /// </summary>
    public Func<IReadOnlyList<AlarmCheck>> UsageAlarmChecks { get; init; } = () => [];

    /// <summary>
    /// `task costs --window` and `task costs --since &lt;time&gt;` (task 57d6d241): what each session spent since the time
    /// given, or since the current five-hour window began when none is (ClaudeSessions.SpentSince in the app, from the usage
    /// reckoning's calls; SpentSinceCosts). An init property for the same reason as Transcript; the default refuses.
    /// </summary>
    public Func<Maybe<DateTimeOffset>, Result<SpentSince>> Spent { get; init; } =
        _ => Result.Failure<SpentSince>("What sessions spent in the limit window is not available in this copy of Deskbar");

    /// <summary>
    /// `usage-alarm test <signal>`: the trip that signal makes, handed to the usage investigator as a real one would be
    /// (UsageInvestigationActions.Trip in the app, which applies its cooldown and day's cap), so the live check needs no
    /// burst. An init property for the same reason as Transcript; the default refuses.
    /// </summary>
    public Func<UsageSignal, Result<string>> UsageAlarmTest { get; init; } = _ => Result.Failure<string>("The usage alarm is not available in this copy of Deskbar");

    /// <summary>
    /// The usage watch's hold (section 3 of the same design; Core's UsageHold, ClaudeSessions.HoldReason in the app): its
    /// reason while reload storm or early limit holds Deskbar's own work, none otherwise. Read when `usage-hold`
    /// arrives. An init property for the same reason as Transcript; the default holds nothing.
    /// </summary>
    public Func<Maybe<string>> UsageHoldReason { get; init; } = () => Maybe<string>.None;

    /// <summary>
    /// `usage-hold off`: the hold ends now (ClaudeSessions.ReleaseHold in the app), refused when nothing is held. The
    /// investigator runs it when Petre picks that option. An init property for the same reason as Transcript; the default
    /// refuses.
    /// </summary>
    public Func<Result<string>> UsageHoldOff { get; init; } = () => Result.Failure<string>("The usage alarm is not available in this copy of Deskbar");

    /// <summary>
    /// `machine-busy status` (Deskbar task c454d19a): the machine-busy hold now in words (ClaudeSessions.MachineBusyNow in
    /// the app): the averages, whether it holds Deskbar's work, and what the last soft pause did to the CPU. None in a
    /// copy of Deskbar that reads no load. An init property for the same reason as Transcript.
    /// </summary>
    public Func<Maybe<string>> MachineBusyNow { get; init; } = () => Maybe<string>.None;

    /// <summary>
    /// The load for `task overview`'s opening lines and `machine-busy status`'s holding list (task 42c36ad7,
    /// ClaudeSessions.MachineLoadNow in the app): the averages, the spell, and the tasks asked to finish their step. None
    /// in a copy of Deskbar that reads no load. An init property for the same reason as Transcript.
    /// </summary>
    public Func<Maybe<MachineLoadNow>> MachineLoadNow { get; init; } = () => Maybe<MachineLoadNow>.None;

    /// <summary>
    /// This PC's load as placement's overflow line reads it (server-first placement PR 3, SessionPlacement.WhyNotHere): the CPU and
    /// memory averages over the busy hold's window and the sessions in a turn (ClaudeSessions in the app), for
    /// `remote status` and `remote overflow status`. An init property for the same reason as Transcript; the default knows
    /// nothing, which reads as under every line.
    /// </summary>
    public Func<ThisPcLoad> PlacementLoad { get; init; } = () => ThisPcLoad.Unknown;

    /// <summary>
    /// `cleanup` and `cleanup --dry-run` (Deskbar task f3a15645, WorktreeCleanup in the app): STARTS a worktree sweep in
    /// the background (argument: dry run, which only judges) and returns at once with a sentence saying so, or a failure
    /// when one already runs. It never waits for the sweep, which would hold the control pipe (RemoteControl.Cleanup.cs).
    /// An init property for the same reason as Transcript; the default refuses.
    /// </summary>
    public Func<bool, Result<string>> WorktreeCleanupStart { get; init; } =
        _ => Result.Failure<string>("no worktree cleanup in this copy of Deskbar");

    /// <summary>
    /// `cleanup report`: the text of the last finished sweep (dry run or real, with its time), "no sweep has finished yet",
    /// or "a sweep is running since HH:mm". An init property for the same reason as Transcript.
    /// </summary>
    public Func<string> WorktreeCleanupReport { get; init; } = () => "no worktree cleanup in this copy of Deskbar";

    /// <summary>
    /// The line `task overview` carries when worktrees are kept for Petre to judge (WorktreeCleanup.KeptLine in the app,
    /// "N worktrees kept for you to judge (deskbar.cmd cleanup --dry-run, then cleanup report, lists them)"); none when there are none. An init
    /// property for the same reason as Transcript.
    /// </summary>
    public Func<Maybe<string>> WorktreeKeptLine { get; init; } = () => Maybe<string>.None;
}
