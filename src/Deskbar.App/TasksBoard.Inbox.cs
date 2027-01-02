using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE INBOX VIEW, THE BOARD'S HALF (Deskbar task 740a2231, slice 1; design: the workspace's notes\tasks-inbox-design.md).
// The Inbox is a fourth view of the tasks panel beside List, Matrix and Stats: three tabs, Needs you, Claude and Notes,
// over exactly the lines the List shows, and a task opened as a page inside the panel instead of a thread unfolded in
// the list. The board decides, the window draws (TasksWindow.Inbox*.cs), as for every other view.
//
// WHAT THE BOARD ADDS, and nothing more:
//   * whether the Inbox shows: the remembered choice (TasksPanelState.Inbox, the default since task 43a11881), and not
//     while Stats shows. While it shows the view's Matrix is off, so the List's groups stay the one list of lines
//     every lookup reads (DrawnRows, RowFor, OpenMenuFor, Draws): the Inbox draws those very rows;
//   * the three tabs (InboxTabs.Split in Core) from the List's own groups and nesting, with the two facts the List does
//     not group by: handed back (TaskItem.HandedBack) and stopped on the usage limit (the status line ClaudeSessions
//     writes, LimitLine);
//   * two actions: ShowInbox (the view switch) and OpenPage (a line's click: picked and its thread open, never toggled
//     shut, which is the difference from Pick).
// Every other click of the Inbox calls what the List calls.
public sealed partial class TasksBoard
{
    // A project line's assistant words (step 2 of the project assistant design): its open question, else its answer not
    // yet read, from its day record (AppState.Assistants), today's only, as the manager line read the manager's.
    InboxProjectSummary WithAssistant(InboxProjectSummary summary)
    {
        var record = manager.State.Assistants?.GetValueOrDefault(summary.Project);
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (record is null || record.Day != today) return summary;
        // A permission question the assistant waits on comes first (review finding): it is paused until he answers on its page.
        var permission = permissions?.OfManager.Any(p => p.Request.SessionId == record.SessionId) == true;
        var says = permission ? Maybe.From("asks for a permission: open its page to answer")
            : record.Question is { } question ? Maybe.From(question) : record.Answer is { } answer ? Maybe.From(answer) : Maybe<string>.None;
        return summary with { AssistantSays = says, AssistantAsks = permission || record.Question is not null, AssistantUnread = record.Unread };
    }

    // CLOSE FINISHED ON A PROJECT'S LINE (Deskbar task d1e06aa0, Petre: "add a button to close all done, finished, not
    // pinned, not waiting tasks"). Core picks the tasks (InboxProjects.ClosesWithFinished); the board closes them the way a
    // tick closes one (Close), so each keeps the usual undo window. The project is usually folded, its lines out of sight,
    // so the row offers its own Undo while what the press closed is still in its undo window.
    //
    // WHICH TASKS THE UNDO IS FOR: the ones this project's press closed, remembered in closedByFinished, and only while
    // each is still pending. Not read back from Core's list (review finding): Core sees the real board, where a task just
    // closed is Closed already, so it drops out of FinishedToClose at once and could never be found there again.
    readonly Dictionary<Guid, IReadOnlyList<Guid>> closedByFinished = [];

    // The project's summary with Close finished's count and Undo as the board knows them (see the comment above):
    //   * Closing: what its last press closed, still in the undo window;
    //   * FinishedToClose without a task the press would skip anyway, so the count never promises a close that does not
    //     happen (review finding: a Done parent whose open subtask holds its close, CloseHeldByCount, was counted, and the
    //     button pressed did nothing).
    InboxProjectSummary WithClosing(InboxProjectSummary summary)
    {
        var closing = closedByFinished.GetValueOrDefault(summary.Project, []).Where(pendingCloses.ContainsKey).ToArray();
        if (closing.Length == 0) closedByFinished.Remove(summary.Project);
        var rest = summary.FinishedToClose.Where(id => !pendingCloses.ContainsKey(id) && tasks.Board.CloseHeldByCount(id) == 0).ToArray();
        return summary with
        {
            FinishedToClose = rest,
            Closing = closing,
            Actions = summary.Actions.Select(a => a.Kind == ProjectActionKind.CloseFinished ? a with { Count = rest.Length } : a).ToArray(),
        };
    }

    /// <summary>
    /// A project line's Close finished (Deskbar task d1e06aa0): closes each of <paramref name="ids"/>, with its undo
    /// window, skipping any the board would refuse or ask about first (see the comment).
    /// </summary>
    // A tick on one task may open a menu instead of closing (Close: a task Claude still works on, one not finished, a
    // parent with an open subtask). A bulk press asks nothing: those are left as they are, and so is anything that moved
    // on since the row was drawn (no longer Done, pinned meanwhile, already closing). The filter runs per task after the
    // previous close, so a done subtask its parent's close already carried is seen closed and skipped. The rest close one
    // by one through Close; its own report of each is overwritten by one report of them all at the end, so a refusal in
    // the middle is not wiped by the success after it (review finding).
    public Result CloseFinished(Guid project, IReadOnlyList<Guid> ids)
    {
        var results = ids.Distinct()
            .Select(id => tasks.Board.Tasks.FirstOrDefault(t => t.Id == id))
            .Where(task => task is { IsOpen: true, Status: TaskStatus.Done, PinnedOnTop: false }
                && !pendingCloses.ContainsKey(task.Id)
                && tasks.Board.CloseHeldByCount(task.Id) == 0
                && !TaskBoard.ClaudeStillWorking(task)
                && !tasks.Unfinished(task))
            .Select(task => (task!.Id, Closed: Close(task.Id)))
            .ToArray();
        // Every task the press closed (a refused one stays open and has no undo window).
        closedByFinished[project] = results.Where(r => r.Closed.IsSuccess).Select(r => r.Id).ToArray();
        var combined = Result.Combine(results.Select(r => r.Closed).ToArray());
        // Redrawn once more so the row's Undo shows (Close's own redraws ran before closedByFinished was set).
        Refresh();
        return Report(combined);
    }

    // --- a project's snooze (Deskbar task c6dc34b6; Core's ProjectSnoozes and ProjectSnoozing) ----------------------------

    /// <summary>A project line's Snooze menu: the project and every open task under it sleep until the chosen time.</summary>
    public Result SnoozeProject(Guid project, SnoozeChoice choice) =>
        ChangeProjectSnooze(project, (s, local) => ProjectSnoozes.Snoozed(s, TaskSnooze.Until(choice, local, TimeZoneInfo.Local.GetUtcOffset)));

    /// <summary>The menu's "Every weekend" switch: on, the project sleeps from Saturday 00:00 to Monday 09:00 every week.</summary>
    public Result SetProjectWeekends(Guid project, bool on) => ChangeProjectSnooze(project, (s, _) => s with { Weekends = on });

    /// <summary>Wake now: the project and the tasks that slept with it come back (for the rest of a weekend the switch slept).</summary>
    public Result WakeProject(Guid project) =>
        ChangeProjectSnooze(project, (s, local) => ProjectSnoozes.Woken(s, local, TimeZoneInfo.Local.GetUtcOffset));

    Result ChangeProjectSnooze(Guid project, Func<ProjectSnooze, DateTimeOffset, ProjectSnooze> change)
    {
        var local = now().ToLocalTime();
        var changed = ProjectSnoozing.Change(manager, tasks, project.ToString(), s => change(s, local), local, TimeZoneInfo.Local.GetUtcOffset);
        // The board pulses its own redraw when tasks change; a switch flipped on a project with nothing asleep changes
        // only state.json, so the menu's tick needs this one.
        Refresh();
        return Report(changed.IsSuccess ? Result.Success() : Result.Failure(changed.Error));
    }

    // THE TASKS FILED UNDER A PROJECT ASLEEP NOW (Deskbar task a371fff4): every task whose workspace is in a sleeping
    // project, asleep itself or not, so the Inbox's cards leave them out (InboxView.WithAsleep). Empty, and no board walk,
    // while no project sleeps. "Asleep now" is the same test SleepingProjectsNow uses for the quiet project lines.
    IReadOnlySet<Guid> TasksOfSleepingProjects(IReadOnlyList<TaskProject> projects)
    {
        var local = now().ToLocalTime();
        var sleeping = projects
            .Where(p => ProjectSnoozing.SleepsUntil(manager, p.Id, local, TimeZoneInfo.Local.GetUtcOffset).HasValue)
            .Select(p => p.Id)
            .ToHashSet();
        if (sleeping.Count == 0) return new HashSet<Guid>();
        var projectOf = TaskProjects.ProjectOf(projects);
        return tasks.Board.Tasks
            .Where(t => t.WorkspaceId.Bind(projectOf).Map(project => sleeping.Contains(project)).GetValueOrDefault(false))
            .Select(t => t.Id)
            .ToHashSet();
    }

    // The projects asleep now, in the projects' order, with how many of the tasks asleep with each wait on him.
    IReadOnlyList<SleepingProject> SleepingProjectsNow(IReadOnlyList<TaskProject> projects)
    {
        var local = now().ToLocalTime();
        return projects
            .Select(p => (p, until: ProjectSnoozing.SleepsUntil(manager, p.Id, local, TimeZoneInfo.Local.GetUtcOffset)))
            .Where(x => x.until.HasValue)
            .Select(x => new SleepingProject(x.p.Id, x.p.Name,
                ProjectSnoozes.SleepText(manager.State.ProjectSnoozes![x.p.Id], x.until.Value.ToLocalTime(), local),
                tasks.Board.Tasks.Count(t => t.IsOpen && t.Status == TaskStatus.WaitingOnYou
                    && t.SleepsWithProject.HasValue && t.SleepsWithProject.Value == x.p.Id && t.IsSnoozed)))
            .ToArray();
    }

    /// <summary>The Undo beside Close finished (Deskbar task d1e06aa0): every task its press closed that is still in its undo window comes back.</summary>
    public Result UndoClosing(Guid project)
    {
        var ids = closedByFinished.GetValueOrDefault(project, []).Where(pendingCloses.ContainsKey).ToArray();
        closedByFinished.Remove(project);
        return Report(Result.Combine(ids.Select(Undo).ToArray()));
    }

    // The Inbox is on show: chosen, and Stats is not over it.
    bool InboxShown => PanelState.Inbox && !statsShown;

    /// <summary>
    /// The view switch's Inbox (and `tasks-window inbox`): the panel shows the Inbox, remembered across opens and
    /// restarts. Leaves Stats, as List and Matrix do.
    /// </summary>
    public void ShowInbox(bool on)
    {
        // Another view: the lines he closed in the one he leaves go (task 0469ea9b, TasksBoard.LineHold.cs). Only on a
        // real change of view: a press on the view already shown leaves them.
        if (statsShown || PanelState.Inbox != on) EndPendingCloses();
        statsShown = false;
        // A no-op write when it is already so (SaveTasksPanel compares); the redraw then still runs, for Stats' sake.
        _ = manager.SaveTasksPanel(PanelState with { Inbox = on });
        Refresh();
    }

    /// <summary>
    /// The Manager button and the manager line (task 6c4c067f; spec docs/superpowers/specs/2026-11-28-manager-inbox-page-design.md):
    /// the panel comes forward (opening when it was hidden) on the Inbox, with the manager's page over the list, the way a
    /// click on an Inbox line opens a task's page. The App makes sure today's manager exists beside this
    /// (ManagerActions.Open without attach); the page reads its transcript and writes to it through SendToManager.
    /// </summary>
    // Since task 71aae045 the Manager button opens the manager's own docked panel (TasksBoard.ManagerDock.cs, ShowManager);
    // this page over the Inbox is what a board without that dock still shows (the tests of the page).
    void ShowManagerInInbox()
    {
        Show();
        statsShown = false;
        _ = manager.SaveTasksPanel(PanelState with { Inbox = true });
        window.ShowManagerPage();
        Refresh();
    }

    /// <summary>
    /// Whether the user is looking at the manager's page: the panel is open and draws it. The manager's answer then needs
    /// no "Manager answered" line, as when its terminal window is in front (ManagerQuestion.AfterStop's inFront).
    /// </summary>
    public bool ManagerPageInFront => (IsOpen && window.ManagerPageShown)
        // ...or the manager's docked panel is open and draws it (task 71aae045).
        || (ManagerDockOpen && managerWindow is { IsVisible: true } docked && docked.ManagerPageShown);

    // List or Matrix chosen: the Inbox is left, and remembered as left. The caller redraws.
    void LeaveInbox() => _ = manager.SaveTasksPanel(PanelState with { Inbox = false });

    /// <summary>
    /// An Inbox line's click: the task picked, in both views, and its thread open, which is what the Inbox draws as the
    /// task's page. Unlike Pick it never folds a thread that was open already (from the List, or left open), since a click
    /// on a line is always "open this".
    /// </summary>
    public void OpenPage(Guid id)
    {
        // His touch (Deskbar task acca670c): the open is stamped, which puts the task on top of the Recent tab. Quietly
        // (TaskService.Opened has why), so the one Refresh below draws it.
        tasks.Opened(id);
        selection.Select(id);
        expanded.Add(id);
        Refresh();
    }

    // Whether a waiting task's last word is Petre's reply, a comment or a prompt typed in its terminal (task 1500626c,
    // "when the last message is mine, remove from questions"): the Inbox then draws it under the Claude tab's "Your reply"
    // with a working or idle mark instead of among the questions. A turn the session ran after it and ended is Claude's
    // answer, which puts it back. The prompt and turn times are read at each redraw.
    // A recheck he pressed counts as his word while Claude is at work on it (task d2ad43c0, RepliedTasks.RecheckUnderWay), so
    // the line shows the working mark then; takingMessage covers a cold resume that has not begun its turn yet.
    bool Replied(TaskItem task) => RepliedTasks.LastWordIsYours(task, tasks.ReplyTimes, tasks.TurnsStarted, tasks.TurnsEnded, takingMessage, now());

    // Claude is at work on a recheck he pressed (task d2ad43c0): a deploy wait wears the working mark meanwhile
    // (InboxTabs.MarkOf's `rechecking`). Asked only of a waiting task, as the deploy wait is one.
    bool Rechecking(TaskItem task) =>
        task.Status == TaskStatus.WaitingOnYou && RepliedTasks.RecheckUnderWay(task, tasks.TurnsStarted, tasks.TurnsEnded, takingMessage, now()).HasValue;

    // Whether one of the task's own pull requests is open by what GitHub last said (InboxTabs.HasOpenPullRequest, which
    // says why that answer is RunningChangeWatch's): the Inbox then draws a task with nothing asked and no turn running as
    // waiting for merge, under the Claude tab's "Waiting for merge", instead of idle. Read at each redraw; a changed answer
    // pulses TaskService.Changed, which redraws.
    bool WaitsForMerge(TaskItem task) => InboxTabs.HasOpenPullRequest(task, tasks.StateOf);

    // WHETHER THE TASK'S MARK IS WaitsForMerge (Deskbar task 4d890f8c): the one test behind the Filter sheet's "Waiting for
    // merge" chip, its count and the go-to-task check. It asks InboxMarkOf, which hands InboxTabs.MarkOf the tests the
    // Inbox's own split hands it, so the chip and the Claude tab's section share one definition and cannot drift. An open
    // pull request is a condition of the mark, so it is asked first: the cheap test keeps the marks of every other task
    // from being worked out at each redraw.
    bool MarkWaitsForMerge(TaskItem task) => WaitsForMerge(task) && InboxMarkOf(task) == InboxMark.WaitsForMerge;

    // THE MARK A TASK'S INBOX LINE WOULD WEAR, for one task on its own (task 35bdee23: the subtasks a parent's page lists
    // at its top show the same tiles the Inbox's lines do). The same tests WithInbox hands InboxTabs.Split, so a subtask's
    // tile on its parent's page is the one its own line shows: the "?" while it asks, the merge glyph, the deploy wait,
    // working or idle by the session list, finished. The one thing Split adds, a replied parent that still asks through a
    // subtask under it (blockReplied), is about where a block is drawn and does not apply to a single tile.
    InboxMark InboxMarkOf(TaskItem task) =>
        InboxTabs.MarkOf(task, LimitWait(), busy: knowsActivity() ? Busy : null,
            hollow: t => tasks.DeliveryOf(t).Shipping, asksPermission: AsksPermission,
            @unchecked: t => tasks.DeliveryOf(t).Unchecked, replied: Replied, waitsForMerge: WaitsForMerge,
            waitsForMachine: InboxMarks.WaitsForMachine(knowsActivity()), waitsForSlot: SlotWait(), rechecking: Rechecking);

    // The panel's test for "Waiting for a slot" and the queue mark (InboxMarks.SlotWait, task 0a64f87a): one test for the
    // section, the lines' marks, a subtask's tile and the Claude card's queued count.
    Func<TaskItem, bool>? SlotWait() => InboxMarks.SlotWait(knowsActivity(), tasks.WaitsForSlot, Busy, tasks.WakeWaitsForUsage);

    // The panel's test for "Usage limit" (InboxMarks.WaitsForLimit), with the wakes CommentWaker holds for the usage rather
    // than a slot (Deskbar task a70d8864, TaskService.WakeWaitsForUsage): one test for the section, the marks and the tiles.
    Func<TaskItem, bool> LimitWait() => InboxMarks.WaitsForLimit(knowsActivity(), tasks.WakeWaitsForUsage, knowsActivity() ? Busy : null);

    // The view with the Inbox's lines, while the Inbox shows; untouched otherwise, so List, Matrix and Stats draw from
    // exactly the view they always had. `listed` and `nested` are the List's groups and nesting as View made them;
    // `ownKinds` each task's group before the nesting, for the tab a line under a pinned parent counts in (task c3cceeb0).
    // `unfiltered` is the same listing with every hiding filter cleared (TasksBoard.View's Unfiltered), for the cards'
    // "of N" (task e11a8854); made only while a hiding filter is on.
    // `unfolded` is the same listing before any subtask was folded or moved into an open thread (TasksBoard.View's
    // underParents), for the held subtasks the Claude card counts with no line of their own (task 75f36dbb).
    // THE RED MAINS' FIXES (Deskbar task ac76f81c, RedMainFixes in Core): the task owning each red main's fix, from the
    // repository watch's memory, with how many tasks wait for it. Asked afresh at every paint: the watch changes at each
    // poll, and a red main that turned green must drop its line from the section at once.
    // A FRESH START IN THE INBOX (Deskbar task 517b54c2): a start that went whose session has not begun a turn yet
    // (`freshStart`, ClaudeSessions.AwaitsFirstTurn), until the line can show it working (Busy). InboxTabs.ForStarting and
    // InboxRecent keep such a task under Starting only while it would otherwise sit in a quiet section (Idle, Not started,
    // a quadrant, a day), so it goes Starting, then Working now, and never drops out of sight in between, while a
    // question, a permission prompt or a hold still shows where it belongs. The task's window and line menu keep `starting`.
    bool FreshStart(TaskItem task) => freshStart(task) && !(knowsActivity() && Busy(task));

    IReadOnlyDictionary<Guid, RedMainFix> RedFixes() => RedMainFixes.Of(tasks.Watch, tasks.Board);

    // Asked per line, so it only looks for the owner (a handful of red mains at most) and leaves the counting to RedFixes.
    // The owner and the tasks sharing its fix (RedMain.Fixers, Deskbar-reports #139).
    bool FixesRedMain(TaskItem task) => tasks.Watch.RedMains.Values.Any(red => red.Fixers.Contains(task.Id));

    TasksView WithInbox(TasksView view, IReadOnlyList<TaskGroup> listed, IReadOnlySet<Guid> nested, bool foundById,
        IReadOnlyDictionary<Guid, TaskGroupKind> ownKinds, IReadOnlyList<TaskGroup> unfolded,
        Func<(IReadOnlyList<TaskGroup> Listed, IReadOnlySet<Guid> Nested, IReadOnlyDictionary<Guid, TaskGroupKind> OwnKinds)> unfiltered)
    {
        if (!InboxShown) return view;
        var tabbed = InboxTabs.TabsApply(filter, search.IsBlank, foundById);
        // One split for the lines and, while a filter hides tasks, one more for the totals: the same tests both times, so a
        // line counts in the same tab whether a filter is on or not.
        // THE RECENT TAB'S LINES (Deskbar task 21476d41, InboxRecent): picked from each split's own lines, so the totals'
        // split gets its own Recent count for the card's "of N" too. The local calendar decides today and yesterday.
        var byId = tasks.Board.Tasks.ToDictionary(t => t.Id);
        // The tasks closed as duplicates, by the task each ended up folded into: his touch of one counts for that task in Recent
        // (Deskbar task 5fcddb3a, InboxRecent has the why).
        var duplicates = tasks.Board.DuplicatesByOriginal();
        // The GitHub watch's last look, read once for the project lines' merge chips (InboxProjects.GreenPulls).
        var watch = tasks.Watch;
        var at = now();
        // THE TASKS OF THE PROJECTS ASLEEP NOW (Deskbar task a371fff4, InboxLine.Asleep has the why): their lines stay where
        // they are drawn, but no card counts them, in this split and in the totals' split alike. A snoozed task's own line
        // is marked by Split; this covers the awake tasks a sleeping project still has.
        var asleep = TasksOfSleepingProjects(manager.State.Projects);
        InboxView SplitOf(IReadOnlyList<TaskGroup> groups, IReadOnlySet<Guid> moved, IReadOnlyDictionary<Guid, TaskGroupKind> kinds) =>
            InboxRecent.With(SplitOnly(groups, moved, kinds), id => byId.TryGetValue(id, out var task) ? task : Maybe<TaskItem>.None,
                    id => duplicates[id], at, TimeZoneInfo.Local)
                .WithAsleep(asleep);
        InboxView SplitOnly(IReadOnlyList<TaskGroup> groups, IReadOnlySet<Guid> moved, IReadOnlyDictionary<Guid, TaskGroupKind> kinds) =>
            InboxTabs.Split(groups, moved, tasks.Board, LimitWait(),
                busy: knowsActivity() ? Busy : null,
                hollow: t => tasks.DeliveryOf(t).Shipping,
                tabbed: tabbed, asksPermission: AsksPermission,
                @unchecked: t => tasks.DeliveryOf(t).Unchecked,
                // Held back by the cap on running sessions (task f9b7a6cc): its own section, apart from the working lines. Only
                // while there is a session list (knowsActivity): with the feature off nothing takes a leftover "Waits to" line
                // back, and the task would sit under "starts when one frees" for good.
                // Deskbar task bb52a87a: so is a Claude task whose wake (a merge's news, the stall rule's ask, the manager's
                // comment) waits in CommentWaker for a slot under the pace (TaskService.WaitsForSlot), unless its session works
                // anyway (typed into by hand, say): that one is working, not waiting.
                waitsForSlot: SlotWait(), ownKinds: kinds,
                // A question whose last word is his reply leaves Questions for the Claude tab (task 1500626c).
                replied: Replied,
                // An open pull request with nothing asked and no turn running: "Waiting for merge" in the Claude tab.
                waitsForMerge: WaitsForMerge,
                // Held by the busy machine (task 635f96d2): its own "Machine busy" section and chip, apart from the limit.
                waitsForMachine: InboxMarks.WaitsForMachine(knowsActivity()),
                // A recheck under way shows on a deploy wait too (task d2ad43c0).
                rechecking: Rechecking,
                // A start in flight (task 03b603f9): its own "Starting" section on top, so a task he has just added with
                // Claude started is the first line he sees, not one under "Not started" at the bottom of the Claude tab.
                starting: starting,
                // Deskbar task 517b54c2: a start that went stays under Starting until its first turn, out of quiet sections only.
                freshStart: FreshStart,
                // The owner of a red main's fix (task ac76f81c, RedMainFixes): its merge question heads the merges.
                fixesRedMain: FixesRedMain);
        var inbox = SplitOf(listed, nested, ownKinds);
        // THE FILTERS THAT HIDE TASKS, NAMED (task e11a8854, InboxTabs.Hiding has the why): a chip each under the header
        // while the Filter sheet is folded. And, while any is on and the tabs apply, every tab's count with them all
        // cleared, which the cards show as "of N" where it differs. Not under a search, a search by id, Closed or Snoozed:
        // the cards are dimmed then and count the matches, so a total beside them would compare unlike things.
        var hiding = InboxTabs.Hiding(filter, claudeFilter, where, assigneeFilter, goalFilter, waitingForMerge, hostFilter.HasValue, PersonNow.HasValue);
        IReadOnlyDictionary<InboxTab, int> TotalsOf(InboxView all) => Enum.GetValues<InboxTab>().ToDictionary(tab => tab, all.Count);
        var totals = hiding.Count > 0 && tabbed
            ? unfiltered() switch { var all => TotalsOf(SplitOf(all.Listed, all.Nested, all.OwnKinds)) }
            : null;
        // HELD SUBTASKS COUNT ON THE CLAUDE CARD, FOLDED OR NOT (task 75f36dbb). On 2026-12-07 the busy machine held 32
        // tasks, and the Claude card showed no chip: Petre: "machine is busy and i don't get a
        // chip for it". Most of them were subtasks of one "/iam-check-data" run (26 filed report tasks queued to start,
        // each "Waits to start: machine busy"), and the "Subtasks" box was unticked, so every one of them was folded into
        // its parent and had no line. The card counted lines (InboxView.Marked), so it counted none of them. Folding
        // arranges lines and hides no task (InboxTabs.Hiding says so), so a hold must not vanish with it. The held
        // subtasks the list does not draw, folded into their parent or listed inside its open thread, are counted here
        // and added to the card; the Machine busy and Usage limit sections still show only the lines on show, and the
        // card's tooltip says how many of its count are folded. A subtask folded because its parent is snoozed is not
        // nested (its parent has no line) and stays uncounted, as snoozed work is.
        var listedIds = listed.SelectMany(g => g.Tasks).Select(t => t.Id).ToHashSet();
        var unlined = nested.Where(id => !listedIds.Contains(id)).ToHashSet();
        // The folded subtasks' own lines, as they would be drawn unfolded: none while nothing is folded. Kept apart so the
        // card can both count them (foldedHeld) and name them (HeldTasks below, task 55a33d1d).
        IReadOnlyList<InboxLine> foldedLines = unlined.Count == 0 ? []
            // Every tab, not only Claude's: a nested subtask's line goes to its parent's tab, so one held under a parent in
            // Notes or Needs you would be missed (TasksWindow.ClaudeHeld counts the lines on show the same way).
            // An asleep one (snoozed, or in a sleeping project, Deskbar task a371fff4) is not counted, as Marked skips it.
            : SplitOnly(unfolded, nested, ownKinds).WithAsleep(asleep) switch
            {
                var split => split.Lines.Where(l => unlined.Contains(l.Id) && split.Counts(l)).ToList(),
            };
        var foldedHeld = foldedLines.Count == 0 ? TasksWindow.HeldCounts.None
            : foldedLines switch
            {
                var held => new TasksWindow.HeldCounts(held.Count(l => l.Mark == InboxMark.UsageLimit), held.Count(l => l.Mark == InboxMark.MachineBusy),
                    held.Count(l => l.Mark == InboxMark.WaitsForSlot), held.Count(l => l.Mark == InboxMark.HeldByYou))
                {
                    // The usage alarm's share of the folded ones (task 45dfd9b3), as AlarmHeld below counts the lines'.
                    Alarm = held.Count(l => l.Mark == InboxMark.UsageLimit && byId.TryGetValue(l.Id, out var t) && UsagePace.HeldByAlarm(t.StatusLine)),
                },
            };
        // EVERYWHERE GROUPS THE LINES BY WORKSPACE (task 5fbb78ea, InboxWorkspaceGroups), each workspace one block with its
        // sections inside it (task f99d70e7): only while every workspace is
        // on show and the tabs apply; one workspace on show, or a search, keeps the lines as Split left them. And only
        // while the Filter sheet's "By workspace" box is ticked (task 522f234d, "make grouping by workspace in the tasks
        // optional"): unticked, the lines keep the List's order inside each section and no workspace caption is drawn,
        // since CaptionAt draws one only over a line whose Group is set, and only Arrange sets it.
        // The group button (task 6f96cb6e) shows several workspaces too, so it is grouped as Everywhere is, but only while
        // the workspace in front is in a group: on one that stands alone it shows one workspace.
        var severalWorkspaces = where.Any || Resolve(where).Group.HasValue;
        // A PERSON'S TASKS ARE ONE FLAT LIST (Deskbar task 8de0db06): under a person chip nothing is grouped by workspace or
        // project. A project's tasks are folded behind its line by default, so grouped, the click would have shown project
        // lines and few of the tasks it counted. The workspace chip on each line still says where it belongs.
        var grouped = !PanelState.UngroupWorkspaces && PersonNow.HasNoValue;
        if (inbox.Tabbed && severalWorkspaces && grouped)
        {
            var workspaces = tasks.Board.Tasks.ToDictionary(t => t.Id, t => t.WorkspaceId);
            inbox = inbox with
            {
                // The bar's drawn order, which is the move menu's (view.Places, WorkspaceChipMenu.Entries): pinned rows
                // first and a group's members together. State.Workspaces is only the stored order (review finding). The
                // menu's Recent row comes first and repeats workspaces, so it is left out.
                Lines = InboxWorkspaceGroups.Arrange(inbox.Lines, id => workspaces.GetValueOrDefault(id),
                    view.Places.Where(p => !p.IsGroup && !p.Recent && p.Workspace.HasValue).Select(p => p.Workspace.Value).Distinct().ToArray()),
            };
        }
        // THE INBOX FOLDED BY PROJECT (step 1 of the project assistant design, Core's InboxProjects has the rules): under
        // "Everywhere" with the workspaces grouped, each project's blocks move to the top, under the pinned lines, and its
        // line stands over them as a bar group's caption does (TasksWindow.ProjectCaption). Not under the group button,
        // which shows one bar group's workspaces only.
        var projects = manager.State.Projects;
        var byProject = inbox.Tabbed && where.Any && grouped && projects.Count > 0;
        // The projects asleep now (Deskbar task c6dc34b6): their quiet lines below, and, for the ones that still have a
        // block of awake tasks, that block at the bottom of the list (Deskbar task 7ed2b114, InboxProjects.Arrange).
        var sleeping = byProject ? SleepingProjectsNow(projects) : [];
        if (byProject) inbox = inbox with { Lines = InboxProjects.Arrange(inbox.Lines, TaskProjects.ProjectOf(projects), projects,
            sleeping.Select(p => p.Project).ToHashSet()) };
        // THE SORT (task b6afd4f1, TaskSorts): each caption's lines ordered by the time they show or by their task's cost,
        // after the workspace runs are made, so a sort never mixes two workspaces' captions. The List sorted its own groups
        // by age (View); the Inbox's time is the line's, how long it has been in its state.
        var costs = tasks.Board.Tasks.ToDictionary(t => t.Id, TaskSorts.DollarsOf);
        var closedIds = tasks.Board.Tasks.Where(t => t.Status == TaskStatus.Closed).Select(t => t.Id).ToHashSet();
        inbox = TaskSorts.Sorted(inbox, PanelState.Sort, id => costs.GetValueOrDefault(id), closedIds.Contains);
        return view with
        {
            Inbox = inbox,
            FiltersOn = InboxTabs.FiltersOn(filter, claudeFilter, where, assigneeFilter, goalFilter, PanelState.HideSubtasks,
                // The unticked "By workspace" box counts only where it would group (severalWorkspaces).
                PanelState.UngroupWorkspaces && severalWorkspaces, waitingForMerge, hostFilter.HasValue, PersonNow.HasValue),
            HidingFilters = hiding.Select(f => new InboxFilterChip(f, HidingLabel(f))).ToArray(),
            InboxTotals = totals,
            FoldedHeld = foldedHeld,
            // WHICH TASKS THE CLAUDE CARD'S HELD COUNTS ARE (Deskbar task 55a33d1d, Petre, of the card's hand and its 1:
            // "i can't see what task that hand is for"). The counts cover every tab and the folded subtasks, so the task
            // behind one is often on no line of the Claude tab. The card names them in its tooltip and a click on a count
            // opens its task (TasksWindow.HeldCount). The lines on show first, in drawn order, then the folded ones.
            HeldTasks = inbox.Lines.Concat(foldedLines)
                // Not an asleep line (Deskbar task a371fff4): the counts skip it, so the names must too.
                .Where(l => inbox.Counts(l) && TasksWindow.HeldMarks.Contains(l.Mark) && byId.ContainsKey(l.Id))
                .DistinctBy(l => l.Id)
                .Select(l => new HeldTask(l.Id, l.Mark, byId[l.Id].Title))
                .ToArray(),
            // Of the lines under the usage limit's mark, those the usage alarm holds rather than the limit (task 45dfd9b3).
            AlarmHeld = inbox.Lines.Count(l => inbox.Counts(l) && l.Mark == InboxMark.UsageLimit
                && byId.TryGetValue(l.Id, out var held) && UsagePace.HeldByAlarm(held.StatusLine)),
            // The "By workspace" checkbox, drawn in the Filter sheet while the Inbox shows (TasksWindow.DrawFilters).
            GroupsByWorkspace = !PanelState.UngroupWorkspaces,
            // The workspaces whose lines are folded behind their captions (task 3bec9b6d, TasksWindow.DrawInbox).
            // Projects not opened are folded too (InboxProjects.Folded): a project's tasks are behind its line by default.
            // Nothing is folded under a person chip (Deskbar task 8de0db06): the click asked to see that person's tasks.
            FoldedWorkspaces = PersonNow.HasValue ? new HashSet<Guid>()
                : byProject
                ? InboxProjects.Folded(manager.State.InboxFoldedWorkspaces.ToHashSet(), projects, manager.State.InboxOpenProjects)
                : manager.State.InboxFoldedWorkspaces.ToHashSet(),
            // Each project's line: its waiting counts, do-next list and actions, over every tab's lines (InboxProjects).
            Projects = byProject
                ? InboxProjects.Summaries(inbox.Lines, id => byId.TryGetValue(id, out var task) ? task : Maybe<TaskItem>.None, projects,
                    // The assistants' own do-next lists (step 2, `task project-next`), only today's.
                    nextOf: id => InboxProjects.CurrentNext(manager.State.ProjectNext?.GetValueOrDefault(id), DateOnly.FromDateTime(DateTime.Now)),
                    // Deskbar task 626a3527: the merge chip counts every green open pull request, asked or not.
                    greenOf: task => InboxProjects.GreenPulls(task, watch))
                    .Select(WithAssistant).Select(WithClosing)
                    // Deskbar task f4561130: the red mains of the project's repositories, a red chip each on its head.
                    .Select(summary => projects.TryFirst(p => p.Id == summary.Project) is { HasValue: true } project
                        ? summary with { RedMains = InboxProjects.RedMainsOf(project.Value, watch, tasks.Board.Tasks, at, TaskProjects.ProjectOf(projects)) }
                        : summary)
                    .ToArray()
                : [],
            // Deskbar task c6dc34b6: the projects asleep now, each a quiet line, and the ones that sleep every weekend.
            SleepingProjects = sleeping,
            WeekendProjects = (manager.State.ProjectSnoozes ?? new Dictionary<Guid, ProjectSnooze>()).Where(kv => kv.Value.Weekends).Select(kv => kv.Key).ToHashSet(),
            ProjectOfWorkspace = byProject
                ? projects.SelectMany(p => p.Workspaces.Select(w => (w, p.Id))).DistinctBy(x => x.w).ToDictionary(x => x.w, x => x.Id)
                : new Dictionary<Guid, Guid>(),
            // The "Open in windows" checkbox beside it (task 2d8215a1), and what a line's click does (OpenInboxPage). Not
            // in FiltersOn: it changes where a task opens, not which lines show, so the Filter button does not count it.
            OpensTasksInWindows = PanelState.TasksInWindows,
            // The "Claude lines on the bar" checkbox beside it (task a0dabf4c). Not in FiltersOn either: it changes the
            // bar, not which lines the panel shows.
            ShowsClaudeLinesOnBar = PanelState.ClaudeLinesOnBar,
        };
    }


    // A hiding filter's chip text (task e11a8854), read after the "Only" the row starts with: "Only tasks with a Claude
    // session", "Only Waiting on you", "Only Sparrow", "Only assigned to me", "Only goal: Ship 2.7".
    string HidingLabel(InboxFilter shown) => shown switch
    {
        // It adds tasks rather than hiding any, so it reads after "Showing" (TasksWindow.HidingRow): the chip is still how he
        // sees, with the sheet folded, that the list is not the usual one, and how he turns it off.
        InboxFilter.Status when filter == TaskFilter.OpenAndClosed => "open and closed tasks",
        InboxFilter.Status => FilterName(filter),
        InboxFilter.Claude => claudeFilter switch
        {
            ClaudeSessionFilter.Working => "tasks Claude is working on",
            ClaudeSessionFilter.Idle => "tasks with an idle Claude session",
            _ => "tasks with a Claude session",
        },
        InboxFilter.WaitingForMerge => "tasks waiting for a merge",
        // The server filter (task 5602b339): "Only tasks running on IT-PC094".
        InboxFilter.Host => $"tasks running on {hostFilter.Map(m => MachineName(m)).GetValueOrDefault("the server")}",
        // The person filter (Deskbar task 8de0db06): "Only tasks with Dana Scully".
        InboxFilter.Person => $"tasks with {PersonNow.Map(PersonName).GetValueOrDefault("")}",
        InboxFilter.Workspace => where.Workspace.HasValue ? PlaceOf(where.Workspace).Name : "tasks with no workspace",
        InboxFilter.Assignee => assigneeFilter.Kind.Map(k => k == AssigneeKind.Me ? "assigned to me" : "assigned to Claude").GetValueOrDefault(""),
        _ => goalFilter.Goal.Bind((goals?.Board ?? Deskbar.Core.Goals.GoalBoard.Empty).Get).Map(g => $"goal: {g.Title}").GetValueOrDefault("tasks with no goal"),
    };

    // A TASK WINDOW IN THE INBOX LOOK (TaskDetailWindow.Inbox.cs). While the Inbox is the chosen view (PanelState.Inbox, not
    // InboxShown: Stats laid over the Inbox must not flip a window's look) a task window draws the Inbox's page for its
    // task. The page is drawn by a TasksWindow of its own, from a view of one task: its line with the thread open as
    // DetailOf made it, and the mark the Inbox's own split gives it (went quiet and the usage limit included, which the row
    // alone cannot tell). The List's filters, tabs and search have no part in it: a task window shows its task whatever
    // the panel filters.
    TaskDetailView WithInboxPage(TaskDetailView detail, TaskItem task)
    {
        if (!PanelState.Inbox) return detail;
        var group = new TaskGroup(TaskViews.KindOf(detail.Row.Quadrant), [task]);
        var inbox = InboxTabs.Split([group], new HashSet<Guid>(), tasks.Board, LimitWait(),
            busy: knowsActivity() ? Busy : null,
            hollow: t => tasks.DeliveryOf(t).Shipping,
            tabbed: false, asksPermission: AsksPermission, @unchecked: t => tasks.DeliveryOf(t).Unchecked, replied: Replied,
            waitsForMerge: WaitsForMerge, waitsForMachine: InboxMarks.WaitsForMachine(knowsActivity()), waitsForSlot: SlotWait(),
            rechecking: Rechecking, fixesRedMain: FixesRedMain);
        var page = new TasksView([], "", where, detail.Places, [new TaskGroupView(group.Kind, "", [detail.Row])], "",
            PlaceOf(manager.TaskWorkspaceId))
        {
            Inbox = inbox,
        };
        return detail with { Page = page };
    }

    /// <summary>For the tests: what a task window would be handed for the task now, null for an unknown task.</summary>
    internal TaskDetailView? DetailViewFor(Guid id) =>
        tasks.Board.Tasks.TryFirst(t => t.Id == id).Match(task => (TaskDetailView?)DetailOf(task), () => null);
}

internal sealed partial record TaskDetailView
{
    /// <summary>
    /// The Inbox's page for this task, as a view for the page's own window (TasksWindow.ShowPage). Set only while the Inbox
    /// is the chosen view; null otherwise, and the task window then draws as it always did.
    /// </summary>
    public TasksView? Page { get; init; }
}

internal sealed partial record TasksView
{
    /// <summary>
    /// The projects' lines in the Inbox (step 1 of the project assistant design; Core's InboxProjects), in the projects'
    /// order: each one's waiting counts, do-next list and actions. Empty while the Inbox is not folded by project (no
    /// project, one workspace on show, a search, "By workspace" unticked) and outside the Inbox.
    /// </summary>
    public IReadOnlyList<InboxProjectSummary> Projects { get; init; } = [];

    /// <summary>
    /// The project each workspace is in, while the Inbox is folded by project (see <see cref="Projects"/>): the drawing
    /// reads a workspace's project before its bar group (TasksWindow.GroupOfFor). Empty otherwise.
    /// </summary>
    public IReadOnlyDictionary<Guid, Guid> ProjectOfWorkspace { get; init; } = new Dictionary<Guid, Guid>();

    /// <summary>
    /// The projects asleep now (Deskbar task c6dc34b6, Core's ProjectSnoozes), each drawn as one quiet line under the
    /// Inbox's lines, with a Snooze menu holding Wake now. Only while the Inbox is folded by project, as <see cref="Projects"/>.
    /// </summary>
    public IReadOnlyList<SleepingProject> SleepingProjects { get; init; } = [];

    /// <summary>The projects whose every-weekend switch is on (Deskbar task c6dc34b6), for the tick in their Snooze menu.</summary>
    public IReadOnlySet<Guid> WeekendProjects { get; init; } = new HashSet<Guid>();

    /// <summary>
    /// The Inbox's lines while the Inbox view shows (task 740a2231), null in List, Matrix and Stats. Each line is one of
    /// the Groups' rows, by id.
    /// </summary>
    public InboxView? Inbox { get; init; }

    /// <summary>How many filters are on in the Inbox's Filter sheet, for its button ("Filter · 2"). 0 outside the Inbox.</summary>
    public int FiltersOn { get; init; }

    /// <summary>
    /// The filters in force that hide tasks, each named, for the chips under the Inbox's header while the Filter sheet is
    /// folded (task e11a8854, InboxTabs.Hiding). Empty outside the Inbox and while nothing hides a task.
    /// </summary>
    public IReadOnlyList<InboxFilterChip> HidingFilters { get; init; } = [];

    /// <summary>
    /// Each tab's count with every hiding filter cleared, for the cards' "of N" (task e11a8854). Null while no filter
    /// hides a task, and while the tabs do not apply (a search, Closed or Snoozed).
    /// </summary>
    public IReadOnlyDictionary<InboxTab, int>? InboxTotals { get; init; }

    /// <summary>
    /// The held tasks with no line of their own (task 75f36dbb): subtasks the unticked "Subtasks" box folds into their
    /// parent, or that an open parent thread lists, which wait for the usage limit or for the busy machine. The Claude
    /// card adds them to its held counts. None outside the Inbox and while nothing held is folded.
    /// </summary>
    public TasksWindow.HeldCounts FoldedHeld { get; init; } = TasksWindow.HeldCounts.None;

    /// <summary>
    /// The held tasks behind the Claude card's held counts (Deskbar task 55a33d1d), each with its hold's mark and its title:
    /// the lines on show in drawn order, then the folded subtasks. Empty outside the Inbox and while nothing is held.
    /// </summary>
    public IReadOnlyList<HeldTask> HeldTasks { get; init; } = [];

    /// <summary>
    /// The lines under the usage limit's mark that the usage alarm holds, not the limit (Deskbar task 45dfd9b3,
    /// UsagePace.HeldByAlarm): the Claude card's tooltip names them apart. 0 outside the Inbox.
    /// </summary>
    public int AlarmHeld { get; init; }
}

/// <summary>One task behind a held count on the Claude card (Deskbar task 55a33d1d): its id, its hold's mark and its title.</summary>
internal sealed record HeldTask(Guid Id, InboxMark Mark, string Title);

/// <summary>A hiding filter's chip under the Inbox's header (task e11a8854): which filter, and the words it shows.</summary>
public sealed record InboxFilterChip(InboxFilter Filter, string Label);

/// <summary>
/// A sleeping project's quiet line (Deskbar task c6dc34b6): the project, its name, when it wakes in words
/// (ProjectSnoozes.SleepText) and how many of the tasks asleep with it wait on him meanwhile.
/// </summary>
public sealed record SleepingProject(Guid Project, string Name, string Text, int Waiting);

/// <summary>Running task sessions as the cap counts them, and the cap (task f9b7a6cc), for the bar's footer
/// (FloatingBar.InboxFooter). Running can pass the cap: the user's own starts and comments are not held.</summary>
/// <param name="Anyway">
/// How many of the running were started past the pace with Start anyway (task 3206e543), counted apart on the footer:
/// "8/6 +6 anyway" where "14/6" read as the cap broken. Never more than Running.
/// </param>
/// <param name="AnywayNames">Those tasks' titles, comma-separated, for the tooltip; a string so the record compares by value.</param>
public sealed record ClaudeSlots(int Running, int Cap, int Anyway = 0, string AnywayNames = "")
{
    /// <summary>The running sessions not started anyway: the number shown over the cap.</summary>
    public int Paced => Math.Max(0, Running - Anyway);

    /// <summary>" +6 anyway" after the count while any run, else "".</summary>
    public string AnywayWords => Anyway > 0 ? $" +{Anyway} anyway" : "";

    /// <summary>The tooltip's sentence about them, else "".</summary>
    // They still take slots: FreeSlots counts every running session, these included, so Deskbar's own starts and
    // resumes wait behind them. The tip says so, rather than letting "+6 anyway" read as free. No number: the footer's
    // Cap is the setting, and the pace can be lower (0 under a hold), so "until fewer than 6 run" could be false.
    public string AnywayTip => Anyway > 0
        ? $" {Anyway} of them {(Anyway == 1 ? "was" : "were")} started anyway, past the usage pace: {AnywayNames}. "
          + $"{(Anyway == 1 ? "It still takes a slot" : "They still take slots")}, so Deskbar's own starts wait behind {(Anyway == 1 ? "it" : "them")}."
        : "";
}

internal sealed partial record TasksWindowActions
{
    /// <summary>The view switch's Inbox (task 740a2231): TasksBoard.ShowInbox. None, no Inbox button.</summary>
    public Action<bool>? ShowInbox { get; init; }

    /// <summary>An Inbox line's click: the task picked and its page open (TasksBoard.OpenPage).</summary>
    public Action<Guid>? OpenPage { get; init; }
}
