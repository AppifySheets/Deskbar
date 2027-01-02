using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE TASKS WINDOW'S GROUPING AND FILTERS, pure. Design: docs/superpowers/specs/2026-11-22-tasks-board-design.md,
// "The window", with Task 12's order (progress.md Rulings 25 and 28): the window's List view is grouped as the bar is,
// Waiting on you first (the questions, then the Done tasks, each in its own order, TaskBoard.Pinned), then Covey's quadrants I to IV, each in Petre's manual order
// (TaskBoard.Group), each captioned in Covey's words. Filters by status (Closed among them) and by workspace.
//
// CLAUDE WORKING SITS RIGHT AFTER WAITING ON YOU (task 93fa0b9b, 2026-11-25, Petre: "tasks that have a working claude
// session should sit after waiting on me tasks"). A task Claude is at work on (AtWork: open, not Done, not waiting on
// Petre, a session live on it, the same test as TaskBoard.ClaudeStillWorking) leaves its quadrant's group for a pinned
// "Claude working" block between the Waiting on you block (questions, then Done) and quadrant I, in quadrant order and,
// inside a quadrant, Petre's manual order, so the block keeps his priorities. The Matrix does the same inside each cell:
// the pinned ones first, then working, then the rest. Live, not busy: `claude agents --json` says busy only while a turn
// runs, so a busy test would move a line in and out of the block every time Claude paused for a tool or a background wait.
//
// WORKING, THEN IDLE, INSIDE THAT BLOCK (task 10b49554, 2026-11-26, Petre picked option B of the mockup: "separate claude
// sessions that are actively working from the ones that are idle"). Live still decides who is in the block; whether a
// live session is mid-turn decides where in it. Given a `busy` test (the tasks panel passes ClaudeActivity's, which holds
// a session working through one quiet poll so a line does not flicker), the block is drawn as two groups: ClaudeWorking,
// the tasks with a session working, then ClaudeIdle under a divider, the rest, each in quadrant then manual order. Without
// a test (the search by id's Everywhere, older callers) every live task is in ClaudeWorking, as before.
//
// A status filter keeps the groups: "In progress" shows the quadrants with only their tasks in progress, in the
// same order, so a line sits in the same group whatever the filter. The pinned block holds the Done tasks under the
// questions (task eefb986a, TaskStatusPinning), so "Waiting on you" is that block's questions and "Done" its Done
// tasks, each still under the block's caption. The Claude working block is narrowed the same way.
// Closed tasks have no order of their own (closing takes a task out of it): they are one group, the latest closed
// first, since closing stamps UpdatedAt, the same order `task list --closed` prints.
//
// The window's controller (Deskbar.App.TasksBoard) draws what this returns. It puts a task closed in the window back
// under its earlier status for the six seconds of its Undo before calling here, so a line just closed stays in place
// struck through (the bar's Ruling 10); that substitution is the controller's, and this stays a plain function of the
// board.

/// <summary>
/// The window's status filters. <see cref="Open"/> is the default view: every task but the closed ones, grouped.
/// The other five show one status alone. <see cref="Snoozed"/> shows the snoozed tasks, which no other filter shows.
/// </summary>
//
// SNOOZED (task 6da8d7eb): a snoozed task is out of view, so every filter leaves it out (the pinned Waiting on you block,
// the quadrants, the Matrix and every chip's count) except its own, which lists the open snoozed tasks in one group, the
// first to come back on top. Appended last, so no earlier value moves.
// WAITING ON OTHERS (Deskbar-reports #137, TaskStatus.WaitingOnOthers): out of view like a snoozed task, so the Open view leaves it
// out and only its own filter lists it, in one group, the latest first. Appended last, as Snoozed was.
// OPEN AND CLOSED (Deskbar task 43592bc5, Petre: "give me a filter, that will give me closed tasks alongside the open
// ones"): every task whatever its status, in Everywhere's order: the open groups, Waiting on others, Snoozed, then Closed.
// The out-of-view ones are in it because they are open too, and a filter that adds closed tasks must not drop those.
// Appended last, as the others were.
public enum TaskFilter { Open, WaitingOnYou, Done, InProgress, Backlog, Closed, Snoozed, WaitingOnOthers, OpenAndClosed }

/// <summary>
/// The window's workspace filter: every task (<see cref="All"/>), or only the tasks on one workspace, or only the tasks
/// on none (<see cref="On"/> with no workspace), or only the tasks on whichever workspace is in front
/// (<see cref="Current"/>).
/// </summary>
//
// CURRENT WORKSPACE (task ed1a01fc, 2026-11-25, Petre: "when i change workspace, it should only show me current
// workspace tasks, when selected"). Current is a choice that FOLLOWS: it names no workspace of its own, and whoever
// draws the window turns it into the workspace in front at that moment with Resolved, every time it draws. So a switch
// of desktop narrows the list to the new workspace without anyone picking it again. On a desktop with no name the
// workspace in front is none, and Current then shows the tasks on no workspace, the same as picking "none". Admits on an
// unresolved Current would read it as that "none" filter too; callers resolve it first.
//
// CURRENT GROUP (task 6f96cb6e, 2026-12-04, Petre, on the Inbox's "This workspace | Everywhere": "add this group, IAM.GE"),
// the same idea one level up: the tasks of every workspace in the group of the workspace in front, following a desktop
// switch the way Current does. Resolved needs the group's members for it, which only the caller knows (it holds the
// workspace list); the resolved filter keeps the workspace in front in Workspace, so a note added under it still goes to
// that workspace, and names the group in Group, so two resolved filters print differently (TasksBoard.HoldShape compares
// the printed filter). On a workspace in no group, or on an unnamed desktop, there is no group to follow, and it shows
// what Current would; the choice itself is kept, so the group is back on the next grouped workspace.
public sealed record TaskWorkspaceFilter(bool Any, Maybe<Guid> Workspace)
{
    public static readonly TaskWorkspaceFilter All = new(true, Maybe<Guid>.None);

    /// <summary>The tasks on whichever workspace is in front, resolved again at every draw (see the comment above).</summary>
    public static readonly TaskWorkspaceFilter Current = new(false, Maybe<Guid>.None) { FollowsCurrent = true };

    /// <summary>The tasks of every workspace in the group of the workspace in front, resolved again at every draw.</summary>
    public static readonly TaskWorkspaceFilter CurrentGroup = new(false, Maybe<Guid>.None) { FollowsCurrentGroup = true };

    /// <summary>Whether this is <see cref="Current"/>: a filter that follows the workspace in front.</summary>
    public bool FollowsCurrent { get; private init; }

    /// <summary>Whether this is <see cref="CurrentGroup"/>: a filter that follows the group of the workspace in front.</summary>
    public bool FollowsCurrentGroup { get; private init; }

    /// <summary>Whether the filter follows the desktop in front at all, by its workspace or by its group.</summary>
    public bool Follows => FollowsCurrent || FollowsCurrentGroup;

    /// <summary>A resolved <see cref="CurrentGroup"/>: the group it stands for. None for every other filter.</summary>
    public Maybe<Guid> Group { get; private init; }

    // The workspaces of that group, which Admits lets through. Empty for every other filter. Not printed (a list prints as
    // its type name), which is why Group is there.
    IReadOnlyCollection<Guid> Members { get; init; } = [];

    public static TaskWorkspaceFilter On(Maybe<Guid> workspace) => new(false, workspace);

    /// <summary>
    /// The filter as it applies now: <see cref="Current"/> becomes the filter on <paramref name="current"/>, the workspace
    /// in front (none on a desktop with no name); every other filter is itself. <see cref="CurrentGroup"/> reads as
    /// Current here, since no group is given: callers that offer it use the overload with the group.
    /// </summary>
    public TaskWorkspaceFilter Resolved(Maybe<Guid> current) => Resolved(current, Maybe<Guid>.None, []);

    /// <summary>
    /// As <see cref="Resolved(Maybe{Guid})"/>, and <see cref="CurrentGroup"/> becomes the filter on
    /// <paramref name="members"/>, the workspaces of <paramref name="group"/>, the group the workspace in front belongs to.
    /// With no group (the workspace stands alone, or the desktop has no name) it is the filter on the workspace in front.
    /// </summary>
    public TaskWorkspaceFilter Resolved(Maybe<Guid> current, Maybe<Guid> group, IReadOnlyCollection<Guid> members) =>
        FollowsCurrentGroup && group.HasValue && members.Count > 0 ? On(current) with { Group = group, Members = members }
        : Follows ? On(current)
        : this;

    // A TASK BEING SORTED OUT PASSES EVERY WORKSPACE FILTER (Deskbar task 5fcddb3a, Petre: "sort it out tasks don't show in
    // recent"). It is on no workspace only because the sort-out session is still finding it one, so under "This workspace"
    // or a group the task he had just added was in no tab at all, Recent included. Once it is filed (or the sort-out is
    // over) the flag is gone and its workspace, or its having none, decides as for any task.
    // Open tasks only: Close keeps the flag, and a closed one would sit in every workspace's Closed list for good.
    public bool Admits(TaskItem task) =>
        Any || task is { SortingOut: true, IsOpen: true, WorkspaceId.HasNoValue: true } || (Group.HasValue
            ? task.WorkspaceId.HasValue && Members.Contains(task.WorkspaceId.Value)
            : Workspace.HasValue
                ? task.WorkspaceId.HasValue && task.WorkspaceId.Value == Workspace.Value
                : task.WorkspaceId.HasNoValue);
}

/// <summary>
/// The window's "Assigned" filter (Ruling 57): every task (<see cref="All"/>), or only the tasks assigned to Petre or to
/// Claude. It narrows the List's groups and the Matrix's cells the way the workspace filter does.
/// </summary>
public sealed record TaskAssigneeFilter(Maybe<AssigneeKind> Kind)
{
    public static readonly TaskAssigneeFilter All = new(Maybe<AssigneeKind>.None);
    public static readonly TaskAssigneeFilter Me = new(AssigneeKind.Me);
    public static readonly TaskAssigneeFilter Claude = new(AssigneeKind.Claude);

    public bool Admits(TaskItem task) => Kind.HasNoValue || task.Assignee.Kind == Kind.Value;
}

/// <summary>
/// Which group of the window a task is drawn in: the pinned Waiting on you block, the pinned Claude working block under it
/// (task 93fa0b9b), one of Covey's quadrants (named as the book numbers them), the closed tasks, or the snoozed ones (the
/// Snoozed filter's one group).
/// </summary>
// ClaudeWorking is appended last so no earlier value moves; the order the groups are drawn in is Grouped's, not the enum's.
// ClaudeIdle (task 10b49554) is the idle part of that block, drawn right after ClaudeWorking under a divider.
// WaitingOnOthers (Deskbar-reports #137) is the Waiting on others filter's one group, and in the Inbox All's section above Snoozed.
public enum TaskGroupKind { WaitingOnYou, I, II, III, IV, Closed, Snoozed, ClaudeWorking, ClaudeIdle, WaitingOnOthers }

/// <summary>One group of the window: which group, and its tasks in the order they are drawn.</summary>
public sealed record TaskGroup(TaskGroupKind Kind, IReadOnlyList<TaskItem> Tasks);

/// <summary>One cell of the window's Matrix: its quadrant, and its tasks in the order they are drawn.</summary>
public sealed record TaskCell(Quadrant Quadrant, IReadOnlyList<TaskItem> Tasks);

// Both of the window's filters at once, so the helpers below take one thing to ask. `Keep` (Deskbar task 5fb35a17) names
// the tasks shown past both, and past the status filter too (Grouped): the Inbox's pinned tasks, which only
// the workspace switch hides (InboxTabs.KeepsPin asks it, Deskbar task 314d905f).
sealed record Admit(TaskWorkspaceFilter Workspace, TaskAssigneeFilter Assignee, Func<TaskItem, bool>? Keep = null)
{
    public bool Keeps(TaskItem task) => Keep?.Invoke(task) == true;

    public bool Admits(TaskItem task) => Keeps(task) || Workspace.Admits(task) && Assignee.Admits(task);

    // Whether the open view draws the task: one out of view (snoozed, or waiting for its finished-turn close) is left
    // out, unless it is kept. A PINNED TASK STAYS ON TOP WHILE SNOOZED (Deskbar task 074a1efc, Petre: "i want the pinned
    // items to not be hidden when they're snoozed"): the Inbox's keep (TasksBoard.View's KeptPinned) takes in a snoozed
    // pinned task, so it keeps its line in the Pinned section with the moon mark. Not one with others (Deskbar task
    // a5dbeef0, InboxTabs.KeepsPinAsleep): that one goes to All's Snoozed section. KeptPinned still leaves out a task
    // awaiting its finished-turn close, which is on its way out, not put away.
    public bool Shows(TaskItem task) => !task.IsOutOfView || Keeps(task);
}

/// <summary>
/// Where one of a task's Claude sessions stands, as its thread shows it (TaskViews.SessionList): working or idle while
/// `claude agents --json` lists it, ended once it does not, expired once its transcript is gone too (Claude Code deletes
/// transcripts after 30 days by default), which is the one state with no Open button, since nothing is left to resume.
/// </summary>
public enum SessionState { Working, Idle, Ended, Expired }

/// <summary>
/// One line of a task's session list: the session's full id, when it joined the task, and where it stands.
/// <paramref name="EndedByUser"/> is TaskSession.EndedByUser (Deskbar-reports #32): the user ended it with End, so the task
/// page reads "ended by you" in place of the state word and offers no End button on it. It rides beside State rather than
/// being a fifth SessionState, since Claude Code may keep listing a session for a while after End, and every reader of
/// State (Open, Clear, Compact, the live square) should still see what the list says.
/// <paramref name="Host"/> is TaskSession.Host (Deskbar task 5602b339): the paired server the session runs on, none for
/// this PC, so the task page can put the server's machine chip on the session's line.
/// </summary>
public sealed record SessionView(string Id, DateTimeOffset Joined, SessionState State, bool EndedByUser = false, Maybe<Guid> Host = default);

public static class TaskViews
{
    static readonly IReadOnlyList<(TaskGroupKind Kind, Quadrant Quadrant)> Quadrants =
        [(TaskGroupKind.I, Quadrant.I), (TaskGroupKind.II, Quadrant.II), (TaskGroupKind.III, Quadrant.III), (TaskGroupKind.IV, Quadrant.IV)];

    /// <summary>
    /// The groups the window draws for a filter, empty groups left out (see the header): Waiting on you in its order
    /// (TaskBoard.Pinned), each quadrant in its manual order, the closed tasks the latest closed first.
    /// </summary>
    /// <param name="busy">
    /// Whether a session of the task is working right now (task 10b49554): the Claude working block's tasks it says no to
    /// are drawn in ClaudeIdle after it. None: every task of the block is in ClaudeWorking.
    /// </param>
    /// <param name="hollow">
    /// Whether a Done task's tick is the hollow ring (task a1debf34, TaskBoard.Pinned): the Done tasks show the full discs
    /// first, then the rings. None: the Done tasks in their pin order alone.
    /// </param>
    /// <param name="keep">
    /// The tasks shown whatever the workspace, assignee and status filters say (Deskbar task 5fb35a17): the Inbox passes its
    /// pinned tasks of the workspaces on show (InboxTabs.KeepsPin). Not under Closed or Snoozed, which list other tasks than the open ones.
    /// None: the filters alone decide.
    /// </param>
    public static IReadOnlyList<TaskGroup> Grouped(TaskBoard board, TaskFilter filter, TaskWorkspaceFilter workspaceFilter, TaskAssigneeFilter? who = null,
        Func<TaskItem, bool>? busy = null, Func<TaskItem, bool>? hollow = null, Func<TaskItem, bool>? keep = null) =>
        Grouped(board, filter, new Admit(workspaceFilter, who ?? TaskAssigneeFilter.All, keep), busy, hollow);

    static IReadOnlyList<TaskGroup> Grouped(TaskBoard board, TaskFilter filter, Admit where, Func<TaskItem, bool>? busy = null,
        Func<TaskItem, bool>? hollow = null) =>
        (filter switch
        {
            TaskFilter.Closed => [new TaskGroup(TaskGroupKind.Closed,
                board.Tasks.Where(t => t.Status == TaskStatus.Closed && where.Admits(t)).OrderByDescending(t => t.UpdatedAt).ToArray())],
            TaskFilter.Snoozed => [new TaskGroup(TaskGroupKind.Snoozed,
                board.Tasks.Where(t => t.IsOpen && t.IsSnoozed && where.Admits(t)).OrderBy(t => t.SnoozedUntil.Value).ThenBy(t => t.Id).ToArray())],
            // Waiting on others (Deskbar-reports #137): the tasks of that status that are not snoozed too (a snoozed one is
            // Snoozed's), the latest change first.
            TaskFilter.WaitingOnOthers => [new TaskGroup(TaskGroupKind.WaitingOnOthers, WaitingOnOthers(board).Where(where.Admits).ToArray())],
            // Waiting on you (questions, then Done), then Claude working (task 93fa0b9b) with its idle part (task 10b49554),
            // then the quadrants without the tasks Claude is at work on. A status filter narrows them all alike; Claude
            // working never holds a question or a Done task, so under those two filters it is empty and left out.
            TaskFilter.Open => Pinned(board, where, _ => true, busy, hollow),
            TaskFilter.OpenAndClosed => EveryPart.SelectMany(part => Grouped(board, part, where, busy, hollow)),
            // A kept task (Admit.Keep, the Inbox's pinned ones) shows under any status chip as well.
            _ => Pinned(board, where, t => StatusesOf(filter).Contains(t.Status) || where.Keeps(t), busy, hollow),
        })
        .Where(g => g.Tasks.Count > 0)
        .ToArray();

    /// <summary>
    /// Every task on the board in the section it belongs to, whatever its status: the open view's groups (Waiting on you,
    /// then the quadrants), then Snoozed, then Closed, empty groups left out. No filter applies. The search by id's view
    /// (TaskSearch.Found, task 6e4dc116): a task found by its id is shown wherever it is, closed included.
    /// </summary>
    // Its Done tasks in the List's order, full discs before rings (task a1debf34, hollow as Grouped takes it).
    public static IReadOnlyList<TaskGroup> Everywhere(TaskBoard board, Func<TaskItem, bool>? hollow = null) =>
        Grouped(board, TaskFilter.OpenAndClosed, TaskWorkspaceFilter.All, hollow: hollow);

    // The filters that together hold every task once, in the order Everywhere and Open and closed list them.
    static readonly IReadOnlyList<TaskFilter> EveryPart =
        [TaskFilter.Open, TaskFilter.WaitingOnOthers, TaskFilter.Snoozed, TaskFilter.Closed];

    /// <summary>
    /// How many closed tasks the panel lists beside open ones, under the Open and closed filter or a search with the
    /// "Closed" tick on.
    /// </summary>
    // A CAP, BECAUSE NOTHING IS VIRTUALIZED (Deskbar task 43592bc5): the panel draws every line it is given, and a board in
    // daily use holds over two thousand closed tasks, so without it each keystroke of a search would build them all. The
    // panel says when some are left out (TasksView.ClosedNote), and more words bring an older one into the latest ones.
    // The Closed filter itself is not capped: there the whole history is what was asked for.
    public const int ClosedBesideOpen = 200;

    /// <summary>
    /// The groups with the Closed one cut to its first <paramref name="most"/> tasks, the latest closed, and how many it
    /// held before the cut (0 with no Closed group). The other groups are untouched.
    /// </summary>
    public static (IReadOnlyList<TaskGroup> Groups, int Closed) LatestClosed(IReadOnlyList<TaskGroup> groups, int most = ClosedBesideOpen) =>
        (groups.Select(g => g.Kind == TaskGroupKind.Closed ? g with { Tasks = g.Tasks.Take(most).ToArray() } : g).ToArray(),
            groups.Where(g => g.Kind == TaskGroupKind.Closed).Sum(g => g.Tasks.Count));

    /// <summary>
    /// The Matrix (Ruling 28): Covey's four cells, I to IV, always all four. Each lists its quadrant's open tasks in
    /// their order, the pinned ones first (waiting on Petre, then Done; TaskBoard.Pinned), on top of their own
    /// quadrant's cell, the questions drawn orange as everywhere, then the ones Claude is at work on (task 93fa0b9b),
    /// then the rest. The status filter narrows every cell as it narrows the
    /// List; the closed tasks have no quadrant order, so under "Closed" every cell is empty, and a snoozed task is out of
    /// view, so under "Snoozed" too (the List shows them) and under every other filter it is left out.
    /// </summary>
    // Not split into working and idle (task 10b49554): a compact Matrix line shows no sessions, so a line moving between
    // the two would jump inside its cell with nothing on screen to say why.
    // A cell's Done tasks show the full discs first, then the rings, as the List does (task a1debf34, hollow).
    public static IReadOnlyList<TaskCell> Matrix(TaskBoard board, TaskFilter filter, TaskWorkspaceFilter workspaceFilter, TaskAssigneeFilter? who = null,
        Func<TaskItem, bool>? hollow = null) =>
        Matrix(board, filter, new Admit(workspaceFilter, who ?? TaskAssigneeFilter.All), hollow);

    static IReadOnlyList<TaskCell> Matrix(TaskBoard board, TaskFilter filter, Admit where, Func<TaskItem, bool>? hollow) =>
        Quadrants.Select(q => new TaskCell(q.Quadrant, filter is TaskFilter.Closed or TaskFilter.Snoozed ? []
            : board.Pinned(hollow).Where(t => t.Quadrant == q.Quadrant)
                .Concat(board.Group(q.Quadrant).Where(AtWork))
                .Concat(board.Group(q.Quadrant).Where(t => !AtWork(t)))
                .Where(t => where.Admits(t) && StatusesOf(filter).Contains(t.Status) && !t.IsOutOfView)
                .ToArray()))
            .ToArray();

    /// <summary>The quadrant a group stands for; none for Waiting on you and Closed.</summary>
    public static Maybe<Quadrant> QuadrantOf(TaskGroupKind kind) =>
        Quadrants.TryFirst(q => q.Kind == kind).Map(q => q.Quadrant);

    /// <summary>The group a quadrant's tasks are drawn in.</summary>
    public static TaskGroupKind KindOf(Quadrant quadrant) => Quadrants.First(q => q.Quadrant == quadrant).Kind;

    /// <summary>
    /// A group's caption: "Waiting on you", "Closed", or the quadrant's numeral and Covey's words, two spaces apart
    /// ("I  Urgent and important"; Ruling 28).
    /// </summary>
    public static string GroupName(TaskGroupKind kind) =>
        QuadrantOf(kind).Match(
            q => $"{q.Numeral()}  {q.Words()}",
            () => kind switch
            {
                TaskGroupKind.WaitingOnYou => StatusName(TaskStatus.WaitingOnYou),
                TaskGroupKind.Snoozed => "Snoozed",
                TaskGroupKind.WaitingOnOthers => StatusName(TaskStatus.WaitingOnOthers),
                TaskGroupKind.ClaudeWorking => "Claude working",
                TaskGroupKind.ClaudeIdle => "Claude idle",
                _ => StatusName(TaskStatus.Closed),
            });

    // The pinned block (TaskBoard.Pinned: the questions, then the Done tasks, full discs before rings), narrowed by the filters.
    static TaskGroup Waiting(TaskBoard board, Admit where, Func<TaskItem, bool> shows, Func<TaskItem, bool>? hollow) =>
        new(TaskGroupKind.WaitingOnYou, board.Pinned(hollow).Where(t => where.Shows(t) && where.Admits(t) && shows(t)).ToArray());

    /// <summary>
    /// Whether Claude is at work on the task (task 93fa0b9b, see the header): it is open, not Done and not waiting on
    /// Petre, and a session is live on it. Such a task is drawn in the pinned Claude working block, not its quadrant.
    /// </summary>
    // ClaudeStillWorking leaves a waiting task out itself since task 3cdd0a52, so the two are one test.
    public static bool AtWork(TaskItem task) => TaskBoard.ClaudeStillWorking(task);

    // The pinned Claude working block: each quadrant's tasks Claude is at work on, I to IV, each quadrant in its manual
    // order (TaskBoard.Group), so the block keeps Petre's priorities.
    // With a busy test (task 10b49554) it is two groups: ClaudeWorking holds the tasks it says yes to, ClaudeIdle the rest,
    // each still in that order.
    static IEnumerable<TaskGroup> Working(TaskBoard board, Admit where, Func<TaskItem, bool> shows, Func<TaskItem, bool>? busy)
    {
        var atWork = Quadrants.SelectMany(q => board.Group(q.Quadrant))
            .Where(t => AtWork(t) && where.Admits(t) && where.Shows(t) && shows(t)).ToArray();
        return busy is null
            ? [new TaskGroup(TaskGroupKind.ClaudeWorking, atWork)]
            : [new TaskGroup(TaskGroupKind.ClaudeWorking, atWork.Where(busy).ToArray()),
                new TaskGroup(TaskGroupKind.ClaudeIdle, atWork.Where(t => !busy(t)).ToArray())];
    }

    // The open view's groups in their order: Waiting on you, the Claude working block (one group, or its working and idle
    // parts), then the quadrants without the tasks Claude is at work on.
    static IEnumerable<TaskGroup> Pinned(TaskBoard board, Admit where, Func<TaskItem, bool> shows, Func<TaskItem, bool>? busy,
        Func<TaskItem, bool>? hollow) =>
        new[] { Waiting(board, where, shows, hollow) }.Concat(Working(board, where, shows, busy)).Concat(QuadrantGroups(board, where, shows));

    // A quadrant's group leaves out the tasks Claude is at work on: they are in the Claude working block above.
    static IEnumerable<TaskGroup> QuadrantGroups(TaskBoard board, Admit where, Func<TaskItem, bool> shows) =>
        Quadrants.Select(q => new TaskGroup(q.Kind, board.Group(q.Quadrant).Where(t => where.Admits(t) && where.Shows(t) && !AtWork(t) && shows(t)).ToArray()));

    /// <summary>How many tasks a filter shows, for its chip: a snoozed task counts under Snoozed and nowhere else.</summary>
    // Open and closed is the sum of its parts, so a snoozed task counts in it once.
    public static int Count(TaskBoard board, TaskFilter filter, TaskWorkspaceFilter where, TaskAssigneeFilter? who = null) =>
        filter == TaskFilter.OpenAndClosed ? EveryPart.Sum(part => Count(board, part, where, who))
        : board.Tasks.Count(t => StatusesOf(filter).Contains(t.Status) && (filter == TaskFilter.Snoozed) == t.IsSnoozed
            // A task out of view for its finished-turn close (Deskbar task 4283d685) counts nowhere, as it shows nowhere.
            && !t.AwaitsFinishedClose && where.Admits(t) && (who ?? TaskAssigneeFilter.All).Admits(t));

    /// <summary>
    /// The session a click on a Claude task goes to (spec, "Going to a session": the one waiting on Petre, else the
    /// most recent). A live session comes first; among those, the one that last wrote on the thread (its ask or comment,
    /// so the one waiting on Petre), then the latest joined (SessionRank, Deskbar task 34de1617: a second session that
    /// joined later took the click away from the terminal that had asked). With none live, the same order over all. None
    /// for a note. The bar's line uses the same rule for the icon it shows, so the icon and the click agree, and so do a
    /// comment (CommentWake.PlanFor) and the page's transcript (ClaudeChatSource.Choose).
    /// </summary>
    public static Maybe<TaskSession> SessionToGoTo(TaskItem task) => SessionsToGoTo(task).TryFirst();

    /// <summary>
    /// <see cref="SessionToGoTo(TaskItem)"/> for a click that knows which sessions it can open (<paramref name="opens"/>:
    /// running, or resumable, as ClaudeTaskActions judges them from the latest `claude agents` list and the disk): the
    /// first session in the same order that it can open, else the same session as without it. Open Claude, and whether
    /// a line offers it, go by this (ClaudeTaskActions.GoesTo).
    /// </summary>
    //
    // TASK 6ce93d20 (Deskbar-reports #30, "i can't start a session that has vscode origins": a task page saying "Claude
    // is idle" over a Start Claude button whose press asked "This task already has a Claude session running. Start
    // another one?"). Claude Code goes on listing a background session whose process has ended (ClaudeAgent.HasProcess),
    // and the list keeps such a session live on its task (TaskBoard.Reconcile), so a task can hold two live sessions: the
    // one running in VS Code and an older one with no process. The order above picked whichever wrote on the thread last
    // or joined last. When that was the session with no process and it could not be resumed (its worktree removed), Open
    // Claude had nothing to open, the page offered Start instead, and Start asked about the session still running in VS
    // Code. Such a session is now passed over for the next one that can be opened.
    //
    // Only a session that CANNOT be opened is passed over, not every session that would need a resume (review of the
    // branch): SessionRank keeps the click on the session that asked even after another one joined (WEB-653, a VS Code
    // session joining the task of a terminal session that had asked), and the page's transcript (ClaudeChatSource.Choose)
    // and a typed comment (CommentWake) follow that session too. Putting every running session first would have sent
    // Open Claude to the VS Code window while the page showed the other session's question.
    public static Maybe<TaskSession> SessionToGoTo(TaskItem task, Func<TaskSession, bool> opens) =>
        SessionsToGoTo(task).TryFirst(opens).Or(() => SessionToGoTo(task));

    // Every session of the task, the one a click goes to first (SessionToGoTo's order).
    // Not one that moved to another task (TaskSession.Moved, Deskbar task 7aeaa377): Open would land in that task's work.
    static IEnumerable<TaskSession> SessionsToGoTo(TaskItem task) =>
        task.Sessions.Where(s => !s.Moved).OrderByDescending(s => s.IsLive).ThenByLastWord(task.Comments);

    /// <summary>
    /// The first non-blank line of a markdown text as plain text, for the bar's one-line description: leading list, quote
    /// and heading markers go, a link keeps its words, and emphasis and code markers (**, __, *, _, `) are dropped. An
    /// underscore inside a word (snake_case) is not emphasis and stays. Not a markdown parser, just enough for a line.
    /// A pasted image's line (TaskImages) is never the line shown, so a path never reaches the bar; text that is only
    /// images reads "image".
    /// </summary>
    public static string PlainFirstLine(string markdown)
    {
        // A voice note's recording line (TaskAudio) is not text either: a description of a recording alone reads "recording".
        var heard = TaskAudio.Split(markdown ?? "");
        var parts = TaskImages.Split(heard.Text);
        if (parts.Text.Trim().Length == 0 && parts.Images.Count > 0) return "image";
        if (parts.Text.Trim().Length == 0 && heard.Recordings.Count > 0) return "recording";
        var line = parts.Text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        line = System.Text.RegularExpressions.Regex.Replace(line, @"^(#{1,6}\s+|[-*+]\s+|>\s*|\d+[.)]\s+)", "");
        return PlainInline(line).Trim();
    }

    /// <summary>
    /// A line of markdown with its inline markers taken out: a link keeps its words (with "PR" or "issue", GitHubNames), and emphasis and code markers
    /// (**, __, *, _, `) are dropped. The bar shows a session's question and status line through this (task 08cdb052):
    /// a session writes the pull request it asks to have merged as a link, "[Deskbar #490](https://...)", which the tasks
    /// panel draws as a link to click, and the bar, whose line is one click target picking the task, as "Deskbar PR #490".
    /// Line breaks and the text around the markers are kept as they are.
    /// </summary>
    public static string PlainInline(string markdown)
    {
        var line = GitHubNames.PlainLinks(markdown ?? "");
        line = System.Text.RegularExpressions.Regex.Replace(line, @"(\*\*|__)(.+?)\1", "$2");
        line = System.Text.RegularExpressions.Regex.Replace(line, @"(?<![\w])([*_])(.+?)\1(?![\w])", "$2");
        return line.Replace("`", "");
    }

    /// <summary>
    /// The task's sessions as its thread lists them (spec, "Task history"; tasks-open-claude-sessions design): newest
    /// joined first, each Working or Idle while <paramref name="listed"/> (the latest `claude agents --json`) shows it,
    /// by its Busy; a session the list does not show is Ended while its transcript is there and Expired once Claude Code
    /// has deleted it (<paramref name="transcriptExists"/>), and only an Expired one cannot be opened.
    /// </summary>
    //
    // No list (None) is "cannot tell" (Global Constraints): the feature is off, or `claude` could not be read. The hooks'
    // word stands then, as everywhere else: a session they call live is Idle, since nothing says it is working, and one
    // they ended is Ended or Expired by its transcript. Nothing is ever shown ended BECAUSE the list was unreadable.
    //
    // `working` (task 10b49554) is ClaudeActivity's set: a listed session is Working when it is in it, so the thread says
    // what the line's halo and its part of the Claude working block say. Without it, the row's Busy decides, as before.
    //
    // `waking` (task 94b4a204, 2026-12-03, Petre: "session ended message appears when claude continues working; why is it
    // ended?") says a session is at work although the list cannot show it yet: a list is read only every 15 seconds, so a
    // session resumed or started since the last read is missing from it, and was shown Ended, the task's page saying
    // "Session ended" under a session that was already writing. Measured on that task: a comment resumed the session at
    // 23:53:43, its turn began a second later, and the page still said "Session ended" at 23:53:50. ClaudeTaskActions
    // passes Deskbar's own word for it (a message being taken to it, or a turn its hooks saw begin after the last read,
    // ClaudeActivity.TurnBeganSinceList), and that word wins over the list, listed or not, until the list catches up.
    // Only while there IS a list: with none the hooks' word stands alone, as above.
    //
    // A SESSION ON THE PAIRED SERVER (TaskSession.Hosted, Deskbar task 5602b339) is never in this PC's list, so the list
    // rule above would call a running one Ended, or Expired, since its transcript is on the server too. Its own rule: while
    // the hooks call it live it is Working when the server's latest rows say it is busy (`hostedBusy`, HostedStarts.Busy)
    // or `waking` says so, else Idle; once ended it is Ended, never Expired: the transcript is not gone, only elsewhere.
    public static IReadOnlyList<SessionView> SessionList(TaskItem task, Maybe<IReadOnlyCollection<ClaudeAgent>> listed,
        Func<TaskSession, bool> transcriptExists, IReadOnlySet<string>? working = null, Func<string, bool>? waking = null,
        Func<string, bool>? hostedBusy = null) =>
        task.Sessions
            .OrderByDescending(s => s.Joined)
            .Select(s => new SessionView(s.Id, s.Joined, s.Hosted && !s.Moved ? HostedSessionState(s, hostedBusy, waking) : listed.Match(
                // A session that moved to another task (TaskSession.Moved, Deskbar task 7aeaa377) runs for THAT task: here
                // it is over, whatever Claude Code lists, or this task would show it working on the other task's turns.
                list => s.Moved ? Gone(s, transcriptExists)
                    : waking?.Invoke(s.Id) == true ? SessionState.Working
                    : list.FirstOrDefault(a => a.SessionId == s.Id) is { } agent
                    ? (working?.Contains(s.Id) ?? agent.Busy) ? SessionState.Working : SessionState.Idle
                    : Gone(s, transcriptExists),
                () => s.IsLive ? SessionState.Idle : Gone(s, transcriptExists)), s.EndedByUser, s.Host))
            .ToList();

    // See SessionList: a hosted session's state, from the hooks' word and the server's rows.
    static SessionState HostedSessionState(TaskSession session, Func<string, bool>? hostedBusy, Func<string, bool>? waking) =>
        !session.IsLive ? SessionState.Ended
        : hostedBusy?.Invoke(session.Id) == true || waking?.Invoke(session.Id) == true ? SessionState.Working
        : SessionState.Idle;

    /// <summary>
    /// How many of the task's sessions Claude is working in right now (tasks panel plan, Task 8): its LIVE sessions that
    /// <paramref name="listed"/> (the latest `claude agents --json`) shows Busy. The tasks panel draws each as a session
    /// square with a halo. No list ("cannot tell") is 0: nothing is shown working that nothing says is working.
    /// </summary>
    //
    // Live by the hooks' word AND busy by the list: a session the hooks have ended can linger in the list for a poll, and
    // a halo on an ended session's square would contradict the square's own dim colour.
    public static int WorkingCount(TaskItem task, Maybe<IReadOnlyCollection<ClaudeAgent>> listed) =>
        listed.Match(
            list => task.Sessions.Count(s => s.IsLive && list.Any(a => a.Busy && a.SessionId == s.Id)),
            () => 0);

    static SessionState Gone(TaskSession session, Func<TaskSession, bool> transcriptExists) =>
        transcriptExists(session) ? SessionState.Ended : SessionState.Expired;

    // --- subtasks under their parent in the List (follow-up to the subtasks spec) --------------------------------------

    /// <summary>
    /// The List's groups with every subtask moved to right after its parent (SubtaskOrder), into the parent's group, when
    /// both are shown (<see cref="NestsUnder"/> says which pairs). A group the move empties is left out. <c>Moved</c> is
    /// the subtasks drawn under their parent, whose line then needs no parent's name. The Matrix keeps each task in its
    /// own quadrant's cell.
    /// <para>
    /// <paramref name="pins"/>: the groups are drawn by the Inbox with its tabs, the one place a pin shows, so a parent
    /// pinned to the top of the Inbox takes every subtask, whatever block it is in (task c3cceeb0). The List has no pins
    /// and leaves it false.
    /// </para>
    /// </summary>
    public static (IReadOnlyList<TaskGroup> Groups, IReadOnlySet<Guid> Moved) UnderParents(IReadOnlyList<TaskGroup> groups, bool pins = false)
    {
        var flat = groups.SelectMany(g => g.Tasks.Select(t => (Task: t, g.Kind))).ToArray();
        // GroupBy: a duplicate id (a hand-edited file) must not throw here (review of #467, finding 5).
        var kindOf = flat.GroupBy(x => x.Task.Id).ToDictionary(g => g.Key, g => g.First().Kind);
        // The parents pinned to the top of the Inbox (task c3cceeb0): they take every subtask, whatever block it is in.
        var pinned = pins ? PinnedIds(flat.Select(x => x.Task)) : new HashSet<Guid>();
        bool Movable((TaskItem Task, TaskGroupKind Kind) x) =>
            x.Task.ParentId.Map(p => kindOf.TryGetValue(p, out var k) && NestsUnder(x.Kind, k, pinned.Contains(p))).GetValueOrDefault(false);
        var moved = SubtaskOrder.Nested(flat, x => x.Task.Id, x => x.Task.ParentId, Movable);
        var ordered = SubtaskOrder.UnderParents(flat, x => x.Task.Id, x => x.Task.ParentId, Movable);
        // A moved subtask belongs to its parent's group; every other task to its own.
        var placed = ordered.Select(x => (x.Task, Kind: moved.Contains(x.Task.Id) ? kindOf[x.Task.ParentId.Value] : x.Kind)).ToArray();
        return (groups.Select(g => new TaskGroup(g.Kind, placed.Where(x => x.Kind == g.Kind).Select(x => x.Task).ToArray()))
            .Where(g => g.Tasks.Count > 0).ToArray(), moved);
    }

    /// <summary>
    /// Whether a subtask in group <paramref name="own"/> is drawn under its parent in group <paramref name="parent"/>, the
    /// rule the bar's FloatingBar.UnderParents keeps too. Under a parent in a quadrant or in the pinned block (waiting on
    /// Petre, or Done), yes: a task dropped into a pinned one (task f41d7857, Petre: "neither moving them into
    /// each-other as subtasks. it should") is drawn under it in the pinned block, as it would be under any parent. Two
    /// exceptions. A pinned subtask stays in the pinned block unless its parent is there too: the block is what makes a
    /// question (or finished work) findable, and drawn under a plain parent it would sink below the quadrants' lines. And
    /// nothing moves out of or into the Closed group, which is history. The Claude working block (task 93fa0b9b) keeps
    /// its subtasks the same way: one Claude is at work on stays in the block unless its parent is in the block too, and in
    /// the same part of it, working or idle (task 10b49554): under a parent in the other part it would sit on the wrong
    /// side of the divider.
    /// <para>
    /// A parent pinned to the top of the Inbox (<paramref name="parentPinned"/>, TaskItem.PinnedOnTop) lifts both
    /// exceptions but the Closed one (task c3cceeb0, Petre with a screenshot of a pinned Done parent whose running
    /// subtasks were missing from under it: "parent should always show its subtasks, regardless of their state"). Pinning
    /// is his own choice for that one task, so it outranks the blocks' general rule: a subtask Claude is working on, idle,
    /// or waiting on him is drawn under the pinned parent, at the top of the Inbox, and its own mark still says its state.
    /// </para>
    /// </summary>
    public static bool NestsUnder(TaskGroupKind own, TaskGroupKind parent, bool parentPinned = false) =>
        own != TaskGroupKind.Closed && parent != TaskGroupKind.Closed
        && (parentPinned || own is not (TaskGroupKind.WaitingOnYou or TaskGroupKind.ClaudeWorking or TaskGroupKind.ClaudeIdle) || parent == own);

    // --- subtasks folded into their parent (task 173ef268, the tasks panel's "Subtasks" checkbox) ----------------------
    //
    // Petre's screenshot: a parent with eight subtasks under it filled the panel. Unticked, the checkbox folds subtasks
    // into the parent's line, which already counts them ("· 8 subtasks", SubtaskCountText) and lists them in its thread.
    // Only a subtask whose parent is ON THE LIST folds, so nothing becomes unreachable: a parent filtered out (another
    // workspace, another status) leaves its subtasks on show. One exception, a SNOOZED parent (task 4c01747c, see
    // UnderSnoozedParent below): its subtasks fold though it is off the list. A subtask waiting on Petre never folds, because a
    // question must stay findable, and that is what the pinned block is for.

    /// <summary>
    /// The List's groups with every subtask drawn under its parent (<paramref name="nested"/>, from
    /// <see cref="UnderParents"/>) left out, except one waiting on Petre. UnderParents never nests a closed one, and it
    /// nests a subtask waiting on Petre only under a parent that is pinned too (task f41d7857), where it stays on show,
    /// under that parent. A group the folding empties is left out, as UnderParents leaves out one its move empties.
    /// <para>
    /// <paramref name="keep"/> never folds either (task b0526e18, Petre: "i can't interact with the subtask. i should be
    /// able to"): the panel passes the task it has selected, so a subtask shown from its parent's thread (or picked any
    /// other way) gets a line of its own, with its thread, menu and buttons, until another task is picked.
    /// </para>
    /// </summary>
    /// <para>
    /// <paramref name="snoozedFamily"/> folds too (task 4c01747c, <see cref="UnderSnoozedParent"/>): a subtask whose
    /// parent is snoozed is not nested, because the parent is off the list, yet it folds with the same two exceptions,
    /// and never out of the pinned block or the Claude working block (FamilyFolds).
    /// </para>
    /// <para>
    /// A subtask that blocks a Done parent's close never folds either (task 29d4a541, <see cref="BlocksFinishedParent"/>).
    /// </para>
    /// <para>
    /// Nor does a subtask Claude is at work on (task 4a5143ba, <see cref="AtWork"/>): it stays drawn under its parent.
    /// </para>
    /// <para>
    /// <paramref name="page"/> never folds either (task d5c3b3a9, Petre: "open chats automatically take me to the list,
    /// shouldn't"): the task whose Inbox page is open. A terminal coming to the front moves the selection while the page
    /// stays (TasksWindow.InboxFollowsSelection), so <paramref name="keep"/> alone let a subtask's page fold into its
    /// parent, and a page with no line to draw from goes back to the list (TasksWindow.DrawInboxPage).
    /// </para>
    /// <para>
    /// Nor, while <paramref name="pins"/> (the Inbox with its tabs, as for UnderParents), does a subtask of a parent pinned
    /// to the top of the Inbox (task c3cceeb0, <see cref="UnderPinnedParent"/>).
    /// </para>
    //
    // CLAUDE'S SUBTASKS NEVER FOLD (task 4a5143ba, Petre with a screenshot of a working parent alone under "Working now":
    // "task with subtasks hides the subtasks if the parent is working"). NestsUnder keeps a subtask Claude is at work on
    // in the Claude block, and nests it only under a parent in the same part of the block. So a working subtask kept its
    // own line under an idle parent or a plain note, and folded away under a working parent: the Claude tab showed one
    // working line where several sessions were at work. The Claude block is where Petre sees what Claude is doing, the
    // reason FamilyFolds already spares these, so here too such a subtask keeps its line, drawn under its parent when
    // both are in the same part. AtWork is any live session, working or idle, so an idle subtask under an idle parent
    // keeps its line as well; a subtask with no live session (a backlog note) folds as before. The Matrix keeps its own
    // rule: it has no Claude block, so a parent's state never decided there whether a subtask showed.
    public static IReadOnlyList<TaskGroup> FoldSubtasks(IReadOnlyList<TaskGroup> groups, IReadOnlySet<Guid> nested, Maybe<Guid> keep = default,
        IReadOnlySet<Guid>? snoozedFamily = null, Maybe<Guid> page = default, bool pins = false)
    {
        var finished = FinishedIds(groups.SelectMany(g => g.Tasks));
        // A pinned task in the Snoozed group (All's Snoozed section) keeps no subtask in view (Deskbar task a5dbeef0): only a
        // snoozed task with others gets there pinned (InboxTabs.KeepsPinAsleep), and it went out of view with its family,
        // so its awake subtasks fold as any snoozed parent's do (task 4c01747c). A task waiting on others is out of view the
        // same way (Deskbar-reports #137), pinned by its first thread or not, so its group is left out here too.
        var pinned = pins ? PinnedIds(groups.Where(g => g.Kind is not (TaskGroupKind.Snoozed or TaskGroupKind.WaitingOnOthers)).SelectMany(g => g.Tasks)) : new HashSet<Guid>();
        return groups.Select(g => g with
            {
                // A task pinned to the top never folds for a snoozed ancestor (Deskbar task 074a1efc): a pin is never hidden.
                Tasks = g.Tasks.Where(t => !(nested.Contains(t.Id) || FamilyFolds(snoozedFamily, t) && !(pins && t.PinnedOnTop))
                    || t.Status == TaskStatus.WaitingOnYou || Kept(keep, t) || Kept(page, t) || BlocksFinishedParent(finished, t) || AtWork(t)
                    || UnderPinnedParent(pinned, t)).ToArray(),
            })
            .Where(g => g.Tasks.Count > 0)
            .ToArray();
    }

    /// <summary>
    /// The Matrix's cells with every open subtask left out whose parent is in some cell, unless it waits on Petre or is
    /// <paramref name="keep"/> (two of the List's exceptions above; the List's AtWork one stays out, since the Matrix has
    /// no Claude block to keep a working subtask beside its parent). The Matrix draws no subtask under its parent (each stays in
    /// its own quadrant), so the rule is the List's in its own terms: folded where the parent is on screen to count it.
    /// Every cell stays, empty or not (the Matrix is always four).
    /// </summary>
    /// A subtask in <paramref name="snoozedFamily"/> (task 4c01747c) folds too, though its parent is in no cell.
    public static IReadOnlyList<TaskCell> FoldSubtasks(IReadOnlyList<TaskCell> cells, Maybe<Guid> keep = default,
        IReadOnlySet<Guid>? snoozedFamily = null)
    {
        var shown = cells.SelectMany(c => c.Tasks).Select(t => t.Id).ToHashSet();
        // The List's exception for a Done parent (task 29d4a541) holds here too: its open subtask is what its close waits on.
        var finished = FinishedIds(cells.SelectMany(c => c.Tasks));
        bool Folds(TaskItem t) =>
            t.IsOpen && t.Status != TaskStatus.WaitingOnYou && !Kept(keep, t) && !BlocksFinishedParent(finished, t)
            && ((t.ParentId is { HasValue: true } p && p.Value != t.Id && shown.Contains(p.Value))
                || FamilyFolds(snoozedFamily, t));
        return cells.Select(c => c with { Tasks = c.Tasks.Where(t => !Folds(t)).ToArray() }).ToArray();
    }

    // A SUBTASK UNDER AN OPEN THREAD MOVES INTO IT (task 452487b4). A subtask nested under its parent is drawn on its own
    // line right under the parent's line, but the parent's open thread is drawn there too, between the two: so with the
    // thread open the subtask's line sat below the whole thread, under its comments and comment box, out of sight. Petre
    // met "Close its open subtask first" on such a parent and asked "it doesn't have a subtask, does it?", then "where is
    // it?". While the parent's thread is open its nested subtasks leave the list and the thread draws them, as full lines
    // in its head (TasksWindow.SubtaskShelf), the way it already draws a folded one (task 249a1e8a); closing the thread
    // gives them their lines back.
    // Still shown once (task 0eb943d8): DrawnUnderParents, taken after this, no longer counts them.

    /// <summary>
    /// The List's groups with every subtask nested under a parent whose thread is open (<paramref name="openThreads"/>)
    /// left out, so that thread lists it instead of a line below the thread. Other lines are untouched, and so is a
    /// group, since a nested subtask shares its parent's group (UnderParents moves it there).
    /// </summary>
    public static IReadOnlyList<TaskGroup> IntoOpenThreads(IReadOnlyList<TaskGroup> groups, IReadOnlySet<Guid> nested,
        IReadOnlySet<Guid> openThreads) =>
        groups.Select(g => g with
            {
                Tasks = g.Tasks.Where(t => !(nested.Contains(t.Id) && t.ParentId.HasValue && t.ParentId.Value != t.Id
                    && openThreads.Contains(t.ParentId.Value))).ToArray(),
            })
            .Where(g => g.Tasks.Count > 0)
            .ToArray();

    /// <summary>
    /// The subtasks the List draws on a line of their own right under their parent: those <see cref="UnderParents"/>
    /// nested (<paramref name="nested"/>) that are still in <paramref name="listed"/> after any folding. A parent's open
    /// thread leaves these out (task 0eb943d8, Petre: "it shows up twice"), since the line right below already shows
    /// them; it keeps listing the folded ones and those a filter hides, which have no line to find.
    /// </summary>
    public static IReadOnlySet<Guid> DrawnUnderParents(IReadOnlyList<TaskGroup> listed, IReadOnlySet<Guid> nested) =>
        listed.SelectMany(g => g.Tasks).Select(t => t.Id).Where(nested.Contains).ToHashSet();

    // AN OPEN PAGE KEEPS ITS LINE (task d5c3b3a9, Petre: "open chats automatically take me to the list, shouldn't"). The
    // Inbox draws a task's page from the task's row in the view, and a redraw whose view has no row for it goes back to
    // the list (TasksWindow.DrawInboxPage), which is right for a task he closed or deleted. But a filter could take the
    // row away while he read: the search no longer matching once a session rewrote the status line it matched, the Claude
    // switch once the session ended its turn (it kept only the selected task, and a terminal in front moves the selection
    // away from the page), a status or workspace filter, a session snoozing or closing the task. The line hold
    // (TasksBoard.LineHold.cs) hid it for a while, then let go after 45 seconds untouched, about as long as reading a chat
    // takes, so the page closed by itself. A page stays until he leaves it (the PM's ruling of 2026-11-26), so its task is
    // put back in the view whatever the filters say.

    /// <summary>
    /// The List's groups with the task whose Inbox page is open (<paramref name="page"/>) put back when no filter let it
    /// through: at the end of the group it belongs to under no filter at all (<see cref="FilterListing"/>, every workspace
    /// and assignee), or in a group of its own after the others. Unchanged when no page is open, when the task is gone
    /// from <paramref name="board"/> (deleted), when it is listed already, or when its parent is listed with its thread
    /// open (<paramref name="openThreads"/>), since that thread lists it.
    /// </summary>
    public static IReadOnlyList<TaskGroup> WithOpenPage(IReadOnlyList<TaskGroup> listed, TaskBoard board, Maybe<Guid> page,
        IReadOnlySet<Guid> openThreads, Func<TaskItem, bool>? busy = null, Func<TaskItem, bool>? hollow = null)
    {
        if (page.HasNoValue) return listed;
        var task = board.Tasks.FirstOrDefault(t => t.Id == page.Value);
        if (task is null) return listed;
        var ids = listed.SelectMany(g => g.Tasks).Select(t => t.Id).ToHashSet();
        if (ids.Contains(task.Id)) return listed;
        if (task.ParentId is { HasValue: true } parent && parent.Value != task.Id && ids.Contains(parent.Value) && openThreads.Contains(parent.Value))
            return listed;
        // Grouped over a board of this one task, so it lands in the group its own status, flags and session give it.
        //
        // A TASK WAITING FOR ITS "CLOSE WHEN FINISHED" KEEPS ITS OPEN PAGE (Deskbar task 25497b6c, Petre: "close when done
        // button closes the conversation if it's inside the inbox strip"). The mark takes the task out of every list
        // (TaskItem.AwaitsFinishedClose, IsOutOfView), so grouped as it is it lands in no group and the redraw closed the page
        // he had just pressed the button on. Its group is found as if it were unmarked, and the task itself, mark and all,
        // goes in it, so the page still draws "Keep open" on the button. Only the open page's task: the lists still hide it.
        var groupedAs = task.AwaitsFinishedClose ? task with { CloseWhenFinished = false } : task;
        var own = Grouped(new TaskBoard([groupedAs]), FilterListing(groupedAs), TaskWorkspaceFilter.All, TaskAssigneeFilter.All, busy, hollow)
            .FirstOrDefault() is { } found ? found with { Tasks = [task] } : null;
        if (own is null) return listed;
        return listed.Any(g => g.Kind == own.Kind)
            ? listed.Select(g => g.Kind == own.Kind ? g with { Tasks = [.. g.Tasks, task] } : g).ToArray()
            : [.. listed, own];
    }

    // Whether the task is the one the folding keeps on show (the panel's selected task, task b0526e18).
    static bool Kept(Maybe<Guid> keep, TaskItem t) => keep.HasValue && keep.Value == t.Id;

    // A SUBTASK THAT HOLDS UP A FINISHED PARENT NEVER FOLDS (task 29d4a541; Petre, with a screenshot of a Done parent's
    // Inbox line saying "Close its open subtask first", the subtask nowhere on the list: "subtask should be there for me
    // to interact with, under that task"). A Done task is finished work whose one remaining step is Petre's close, and
    // TaskBoard.OpenSubtasks refuses that close while any subtask is open. With the Subtasks box unticked such a subtask
    // folded into the parent like any other, so the one thing between him and the close had no line to tick, open or
    // close; only the parent's page reached it (task 2106492b). It is his next move as much as a question is, the reason
    // a question never folds, so it keeps its line, drawn under the parent in the pinned block (NestsUnder lets a plain
    // subtask follow a pinned parent) and in the Inbox's Finished section with it. The bar keeps its own rule (task
    // 4c01747c: no subtask lines on the bar with the box unticked); this is the panel's List, Inbox and Matrix.

    // The ids of the Done tasks among those listed: the parents whose open subtasks keep their lines.
    static IReadOnlySet<Guid> FinishedIds(IEnumerable<TaskItem> listed) =>
        listed.Where(t => t.Status == TaskStatus.Done).Select(t => t.Id).ToHashSet();

    /// <summary>
    /// Whether <paramref name="task"/> is an open subtask of a Done task in <paramref name="finished"/>, so it stands
    /// between that parent and its close and keeps its own line when subtasks fold (task 29d4a541).
    /// </summary>
    public static bool BlocksFinishedParent(IReadOnlySet<Guid> finished, TaskItem task) =>
        task.IsOpen && task.ParentId is { HasValue: true } p && p.Value != task.Id && finished.Contains(p.Value);

    // A PINNED PARENT SHOWS ITS SUBTASKS (task c3cceeb0, Petre: "parent should always show its subtasks, regardless of
    // their state"). Pinning a task to the top of the Inbox says he wants that task, and so its family, in sight. The
    // Subtasks box is his general choice for every parent; the pin is the specific one for this parent, so it wins: with
    // the box unticked a pinned parent's subtasks keep their lines under it (NestsUnder draws every one of them there,
    // whatever block it is in). Only while the Inbox shows with its tabs, the one place a pin is drawn: the List has no
    // Pinned section, so there a pinned parent nests and folds like any other. Each such subtask still counts in the tab
    // its own state gives it (InboxTabs.Split's ownKinds). The bar has no pins and keeps its own rule (task 4c01747c);
    // the Matrix draws no subtask under its parent and has no Pinned section, so it folds as before.

    // The ids of the tasks among those listed that are pinned to the top of the Inbox.
    static IReadOnlySet<Guid> PinnedIds(IEnumerable<TaskItem> listed) =>
        listed.Where(t => t.PinnedOnTop).Select(t => t.Id).ToHashSet();

    /// <summary>
    /// Whether <paramref name="task"/> is a subtask of a pinned task in <paramref name="pinned"/>, so it keeps its own line
    /// under that parent when subtasks fold (task c3cceeb0).
    /// </summary>
    public static bool UnderPinnedParent(IReadOnlySet<Guid> pinned, TaskItem task) =>
        task.ParentId is { HasValue: true } p && p.Value != task.Id && pinned.Contains(p.Value);

    // THE SNOOZED PARENT (task 4c01747c, Petre with a screenshot: "unselected subtasks still shows subtasks in the main
    // bar"). He had snoozed the Warehouse parent until the next morning, which takes it off the bar and off the panel's
    // usual views, and with it off the list the rule above ("only a subtask whose parent is ON THE LIST folds") left all
    // eight of its subtasks on show, on both, with the box unticked. Snoozing a parent puts its family out of sight, so
    // with the box unticked its open subtasks fold too, except where the nesting rule would also have kept them (the
    // pinned block, Claude working; FamilyFolds). Nothing becomes unreachable: only a parent the view's filters admit
    // holds its family, so the Snoozed chip lists it, its line counts them and its thread links them, and the box ticked
    // shows them all again. The Snoozed view itself folds none this way (TasksBoard), since it lists snoozed tasks.

    /// <summary>
    /// The ids of the open subtasks with a snoozed open parent, or a snoozed open ancestor further up (a subtask of a
    /// subtask of a snoozed task folds as well): the ones the "Subtasks" checkbox unticked folds though the parent is on
    /// no list. Only a snoozed ancestor <paramref name="counts"/> admits holds its family, so a subtask never folds into
    /// a parent the view would not list even awake: the panel passes its workspace and assignee filters (the Snoozed chip
    /// then lists that parent). The bar goes further, see <see cref="UnderOpenParent"/>.
    /// </summary>
    // A parent waiting on others (Deskbar-reports #137) is out of view like a snoozed one, so its subtasks fold under it too.
    public static IReadOnlySet<Guid> UnderSnoozedParent(TaskBoard board, Func<TaskItem, bool> counts) =>
        UnderAncestor(board, up => up.IsOpen && (up.IsSnoozed || up.Status == TaskStatus.WaitingOnOthers) && counts(up));

    /// <summary>
    /// The ids of the open subtasks whose own parent is open: the bar's fold with the
    /// "Subtasks" box unticked (task 4c01747c, Petre's second screenshot: "↳ test" stayed on the bar under a parent
    /// assigned to Claude, which the bar never lists). The bar is the short view, so there a subtask folds whether or
    /// not its parent has a line of its own; the tasks panel lists every parent and keeps its own rule.
    /// </summary>
    /// Only the direct parent is asked: a grandchild's parent is itself a subtask, open or not, and one under a closed
    /// parent keeps its line (TaskBoard.Close refuses that state, but a hand-edited file can hold it).
    public static IReadOnlySet<Guid> UnderOpenParent(TaskBoard board)
    {
        var open = board.Tasks.Where(t => t.IsOpen).Select(t => t.Id).ToHashSet();
        return board.Tasks
            .Where(t => t.IsOpen && t.ParentId is { HasValue: true } p && p.Value != t.Id && open.Contains(p.Value))
            .Select(t => t.Id).ToHashSet();
    }

    // The open tasks with an ancestor `holds` answers yes for. A broken chain (a parent id with no task, a loop) ends the
    // walk, so it neither hangs nor throws.
    static IReadOnlySet<Guid> UnderAncestor(TaskBoard board, Func<TaskItem, bool> holds)
    {
        var byId = board.Tasks.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
        // Walks up from `at`, one step per task on the board at most, so a loop in the parent ids ends.
        bool Held(Maybe<Guid> at, int left) =>
            left > 0 && at.HasValue && byId.TryGetValue(at.Value, out var up)
            && (holds(up) || Held(up.ParentId, left - 1));
        return board.Tasks.Where(t => t.IsOpen && Held(t.ParentId, byId.Count)).Select(t => t.Id).ToHashSet();
    }

    /// <summary>The panel's <see cref="UnderSnoozedParent(TaskBoard, Func{TaskItem, bool})"/>: a snoozed ancestor its filters admit.</summary>
    public static IReadOnlySet<Guid> UnderSnoozedParent(TaskBoard board, TaskWorkspaceFilter workspaceFilter, TaskAssigneeFilter? who = null) =>
        UnderSnoozedParent(board, new Admit(workspaceFilter, who ?? TaskAssigneeFilter.All).Admits);

    // Whether a task in the snoozed family folds where it is drawn: never a pinned one (a question, or Done work waiting
    // to be closed) and never one Claude is at work on, the two blocks NestsUnder keeps apart for the same reason, so
    // the folding takes nothing out of them that the nesting rule would have left.
    static bool FamilyFolds(IReadOnlySet<Guid>? snoozedFamily, TaskItem t) =>
        (snoozedFamily?.Contains(t.Id) ?? false) && !t.Status.IsPinned() && !AtWork(t);

    // --- subtasks on a line (docs/superpowers/specs/2026-11-24-subtasks-design.md, Petre's pick A) ----------------------

    // How much of a parent's title the breadcrumb keeps, so the subtask's own title keeps most of the line.
    const int BreadcrumbTitle = 22;

    /// <summary>
    /// What goes in front of a subtask's title: "↳ &lt;parent title, cut&gt; › " on a full line (the tasks panel's), "↳ "
    /// alone where there is no room for it (the bar, and the panel's slim line); "" for a task with no parent.
    /// </summary>
    public static string Breadcrumb(string? parentTitle, bool full) =>
        parentTitle is null ? ""
        : !full ? "↳ "
        : $"↳ {(parentTitle.Length <= BreadcrumbTitle ? parentTitle : parentTitle[..BreadcrumbTitle].TrimEnd() + "…")} › ";

    /// <summary>A parent's count of open subtasks in words, "" for none: what follows its title after a " · ".</summary>
    // A no-break space between the number and the word (follow-up: Petre's screenshot had "· 2" end one line and
    // "subtasks" start the next), so the count never splits.
    public static string SubtaskCountText(int count) =>
        count switch { 0 => "", 1 => "1\u00A0subtask", _ => $"{count}\u00A0subtasks" };

    /// <summary>
    /// The tip of an evergreen task's held tick (Deskbar task 8e5b3ab2, TaskItem.Evergreen): it is never done, and the line
    /// menu's Close is the one way to close it.
    /// </summary>
    public const string EvergreenTickTip = "Evergreen: never done. Close it from its menu";

    /// <summary>
    /// Why a parent will not close (TaskBoard.Close refuses it while any of its subtasks is open, task 842e1ba4): what
    /// the refusal says, on the window's problem line, in the bar's message and from `task close`.
    /// </summary>
    public static string CloseSubtasksFirst(int open) =>
        open == 1 ? "Close its open subtask first" : $"Close its {open} open subtasks first";

    // A PARENT HELD BY ITS SUBTASKS OFFERS NO CLOSE (task d73038e1; Petre, with a screenshot of a finished parent's page
    // reading "Finished. Check it and close" above eight open subtasks, some in progress and some waiting on him: "task
    // whose subtasks are waiting on me or are in progress shouldn't be closeable"). TaskBoard.Close already refused such
    // a parent (task 842e1ba4), but the panel still drew every way to try: the Inbox line's tick, the "Close task" hover
    // button, the page's "Close task" row, the List's tick box and the menu's Close, and the page said to close it. The
    // refusal came only after the click. Now none of them is offered while a subtask is open (any open one, the same
    // rule as the refusal, so the two can never disagree), each says why instead, and a finished parent's page says
    // what it waits for rather than asking for the close. The board's refusal stays, for the bar and `task close`.

    /// <summary>
    /// The page's state words for a finished task whose close waits on its open subtasks (task d73038e1), in place of
    /// "Finished. Check it and close": the work of the task itself is done, the close is not his to make yet.
    /// </summary>
    public static string FinishedWaitsForSubtasks(int open) =>
        open == 1 ? "Finished. Waits for its open subtask" : $"Finished. Waits for its {open} open subtasks";

    // How much of a subtask's title the refusal quotes, so the line under the parent's title stays one or two lines.
    const int RefusalTitle = 40;

    /// <summary>
    /// Close's refusal on a parent, naming its open subtasks (task 452487b4, Petre on a screenshot of the refusal with
    /// the subtask out of sight: "it doesn't have a subtask, does it?", then "where is it?"): the count's words followed
    /// by the first subtask's title in quotes, cut at <see cref="RefusalTitle"/>, and "and N more" past the first.
    /// The tick's tooltip keeps the count alone (<see cref="CloseSubtasksFirst(int)"/>), since a tooltip is a hint.
    /// </summary>
    public static string CloseSubtasksFirst(IReadOnlyList<string> openTitles) =>
        openTitles.Count == 0 ? ""
        : $"{CloseSubtasksFirst(openTitles.Count)}: \"{Cut(FirstLineOf(openTitles[0]), RefusalTitle)}\""
          + (openTitles.Count > 1 ? $" and {openTitles.Count - 1} more" : "");

    // A title's first line, trimmed: a pasted title can run to several lines.
    static string FirstLineOf(string title) => title.Split('\n', 2)[0].Trim();

    // The text cut to `max` characters with an ellipsis, whole when it fits.
    // Never between the two halves of a surrogate pair (an emoji), which would leave half a character before the "…".
    static string Cut(string text, int max) =>
        text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)].TrimEnd() + "…";

    /// <summary>
    /// Why a task Claude is still working on will not close (TaskBoard.Close, task 37cd7081): the bar's message, the
    /// window's problem line and `task close` say it, each with its own way past it (the ticks' "Stop Claude and close"
    /// menu, `--stop-claude` on the pipe).
    /// </summary>
    public const string ClaudeStillWorkingRefusal = "Claude is still working on this task. Wait until it is Done, or stop Claude and close it";

    /// <summary>The one item of the menu a tick opens on such a task (FloatingBar.TaskList and TasksWindow).</summary>
    public const string StopClaudeAndClose = "Stop Claude and close";

    /// <summary>
    /// Why a task that is not finished will not close (TaskBoard.Close, task 579f2e4c): it still asks something or has a
    /// live session, and its work is not merged. The bar's message, the window's problem line and `task close` say it,
    /// each with its way past it (the ticks' "Close anyway" menu, `--anyway` on the pipe).
    /// </summary>
    public const string UnfinishedRefusal = "This task is not finished and its work is not merged yet. Answer it, wait for the merge, or close it anyway";

    /// <summary>The one item of the menu a tick opens on a task that is not finished (FloatingBar.TaskList and TasksWindow).</summary>
    public const string CloseAnyway = "Close anyway";

    /// <summary>
    /// The line above "Close anyway" on that menu, which takes no click: what is still open on the task, so the click that
    /// goes past it is made knowing what it drops. A question wins over a session, since the question is what waits on
    /// Petre.
    /// </summary>
    public static string UnfinishedHeader(TaskItem task) =>
        task.Question.HasValue ? "This task still asks you something, and its work is not merged yet."
        : "A Claude session is still on this task, and its work is not merged yet.";

    /// <summary>
    /// The tooltip on a line's tick box, the bar's and the window's alike: what ticking it off does, or, on a parent with
    /// open subtasks, why it will not (the same words the refusal uses), so the reason shows before the click.
    /// </summary>
    // `working` (task 37cd7081): Claude is still at it (TaskBoard.ClaudeStillWorking), so the tick offers to stop it first.
    // `unfinished` (task 579f2e4c): it still asks something or has a live session and is not merged (TaskBoard.Unfinished),
    // so the tick asks before it closes.
    // `openSubtasks` is the count that HOLDS the close (TaskBoard.CloseHeldBy, task a718f630), not every open subtask.
    // `carriesDone`: the task still has open subtasks, all Done, which its close takes along, so the tip says so.
    public static string TickTip(bool claudes, int openSubtasks, bool working = false, bool unfinished = false, bool carriesDone = false) =>
        openSubtasks > 0 ? CloseSubtasksFirst(openSubtasks)
        : working ? "Claude is still working on this: tick to stop Claude and close"
        : unfinished ? "Not finished and not merged yet: tick asks before closing"
        : (claudes ? "Tick off: closes Claude's task" : "Tick off: closes the note")
          + (carriesDone ? " and its done subtasks" : "");

    /// <summary>What goes between a title and its subtask count: " ·" and a no-break space, so the dot stays with the count.</summary>
    public const string SubtaskCountSeparator = " ·\u00A0";

    /// <summary>
    /// What a closed duplicate is called where a closed task says "Closed" (task links,
    /// docs/superpowers/specs/2026-11-25-task-links-design.md): it is stored as Closed plus a link, never as a status.
    /// </summary>
    public const string DuplicateName = "Duplicate";

    /// <summary>The words of each status, as the spec spells them.</summary>
    public static string StatusName(TaskStatus status) => status switch
    {
        TaskStatus.Backlog => "Backlog",
        TaskStatus.InProgress => "In progress",
        TaskStatus.WaitingOnYou => "Waiting on you",
        TaskStatus.Done => "Done",
        TaskStatus.Closed => "Closed",
        TaskStatus.WaitingOnOthers => "Waiting on others",
        _ => status.ToString(),
    };

    /// <summary>
    /// Whether a status filter lists the task, on its status alone (the workspace, assignee, goal and search filters are
    /// asked apart): a snoozed open task only under Snoozed, any other only under a filter naming its status. For the
    /// Stats view's click-through (task 521d2b07, TasksBoard.OpenFromStats), which must land on a list that has the task.
    /// </summary>
    public static bool Lists(TaskFilter filter, TaskItem task) =>
        filter == TaskFilter.OpenAndClosed
        || (task.IsOpen && task.IsSnoozed
            ? filter == TaskFilter.Snoozed
            : filter != TaskFilter.Snoozed && StatusesOf(filter).Contains(task.Status));

    /// <summary>
    /// The open tasks waiting on others (Deskbar-reports #137, TaskStatus.WaitingOnOthers) that are shown as such: not
    /// snoozed (a snoozed one is Snoozed's) and not on their way out for a finished-turn close. The latest change first,
    /// so a thread just answered on top of the list sits on top.
    /// </summary>
    public static IEnumerable<TaskItem> WaitingOnOthers(TaskBoard board) =>
        board.Tasks.Where(t => t is { IsOpen: true, Status: TaskStatus.WaitingOnOthers, IsSnoozed: false, AwaitsFinishedClose: false })
            .OrderByDescending(t => t.UpdatedAt).ThenBy(t => t.Id);

    /// <summary>The status filter that lists the task (see <see cref="Lists"/>): Closed, Snoozed, Waiting on others or Open.</summary>
    public static TaskFilter FilterListing(TaskItem task) =>
        !task.IsOpen ? TaskFilter.Closed : task.IsSnoozed ? TaskFilter.Snoozed
        : task.Status == TaskStatus.WaitingOnOthers ? TaskFilter.WaitingOnOthers : TaskFilter.Open;

    static IReadOnlyList<TaskStatus> StatusesOf(TaskFilter filter) => filter switch
    {
        TaskFilter.Open => [TaskStatus.WaitingOnYou, TaskStatus.Done, TaskStatus.InProgress, TaskStatus.Backlog],
        // A snoozed task waiting on others counts under Snoozed (Count), as any snoozed task does.
        TaskFilter.Snoozed => [TaskStatus.WaitingOnYou, TaskStatus.Done, TaskStatus.InProgress, TaskStatus.Backlog, TaskStatus.WaitingOnOthers],
        TaskFilter.WaitingOnOthers => [TaskStatus.WaitingOnOthers],
        TaskFilter.OpenAndClosed => Enum.GetValues<TaskStatus>(),
        TaskFilter.WaitingOnYou => [TaskStatus.WaitingOnYou],
        TaskFilter.Done => [TaskStatus.Done],
        TaskFilter.InProgress => [TaskStatus.InProgress],
        TaskFilter.Backlog => [TaskStatus.Backlog],
        _ => [TaskStatus.Closed],
    };

}
