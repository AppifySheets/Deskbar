using CSharpFunctionalExtensions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// A TASK LINE'S RIGHT-CLICK MENU AND ITS IN-PLACE EDITOR ON THE BAR (Ruling 44; Petre: "task rightclick should let me
// edit it first, first option"). Design: docs/superpowers/specs/2026-11-22-tasks-board-design.md, "The bar".
//
// Right-clicking a task line opens its menu, Edit first: Edit, then ONE Claude item (task b6f068b1), "Open Claude" on a
// Claude task (task 7f61af2e, the double-click's go without the click that opens the task) or "Start Claude on this" on a
// task no session has joined (Task 9, when the App wires it), then the line's other actions (the two flags, Move to workspace…, Close). Held open the way the bar's other menus are (HoldFadeWhileOpen): the bar neither fades nor
// repaints under it.
//
// Edit opens an editor in the line itself, over the title: a box with the whole title (a title may hold line breaks;
// the line shows its first line). Enter saves through TaskService.Rename, the window's editor and `task rename`'s one
// path; Shift+Enter adds a line break; Esc, a click into another app or the box losing the keyboard cancels. While it is
// open:
//   * no paint runs under it (TaskListMustWait), so a change arriving from a session never takes the text away; the
//     list is painted once it closes;
//   * the bar holds full strength (HoldsFullStrength), as it does while a note is typed;
//   * the bar has the keyboard (Activate, then the box), and when the editor closes the keyboard goes back to the
//     window Petre was typing in when he opened it, as the add box does (GiveTaskKeyboardBack's rule: only a window
//     that still exists, is not Deskbar's own and is on the desktop in front).
public partial class FloatingBar
{
    // The task being edited, its box, and where the keyboard goes back to when the editor closes.
    Guid? editingTask;
    TextBox? taskEditBox;
    nint taskEditReturnTo;

    /// <summary>Whether a task line's editor is open (holds the bar at full strength and holds paints back).</summary>
    internal bool TaskEditing => editingTask is not null;

    /// <summary>For the tests: the open editor, if any.</summary>
    internal TextBox? TaskEditor => taskEditBox;

    /// <summary>For the tests: the last line menu opened by a right-click.</summary>
    internal ContextMenu? TaskLineMenu { get; private set; }

    /// <summary>
    /// "Start Claude on this" (Task 9): the App's ClaudeTaskActions.Offer, which asks first on a task with a running
    /// session, starts in the task's one folder or in the one picked in the folder pick window it opened (modal). Unset, the item is not shown.
    /// </summary>
    internal Action<Guid>? StartClaude { get; init; }

    // "Start when there's room" under Start Claude on this (Deskbar task a535cefa): ClaudeTaskActions.OfferWhenRoom, which
    // may open the folder pick window. None, the item does not show.
    internal Action<Guid>? StartWhenRoom { get; init; }

    /// <summary>
    /// Whether Petre's own act on a task goes ahead (task 7b445bda, Core's ReserveAsk): the App asks him first inside the
    /// usage reserve. Unset (the tests), it always goes.
    /// </summary>
    internal Func<Guid, OwnWork, bool>? GoPastReserve { get; init; }

    /// <summary>
    /// The add box's Enter (Ctrl+Enter before task 64c9eb8f) and play button (task 7b17a573): the App's
    /// ClaudeTaskActions.OfferInBackground, which starts the session with no terminal and opens nothing (Deskbar task
    /// bb7c200c: the bar's "running · pending" chip lists the task). Unset (the tests), the add box falls back to <see cref="StartClaude"/>.
    /// </summary>
    internal Action<Guid>? StartClaudeInBackground { get; init; }

    /// <summary>
    /// The add row's open-in-window button (Deskbar task 567c28f9): the App's ClaudeTaskActions.OfferInBackgroundAndOpen,
    /// <see cref="StartClaudeInBackground"/>'s start, then the task's own window opened in front once the start has gone
    /// off. The action is run just before that window opens, and not at all when none does, so the add row knows whether
    /// to hand the keyboard back. Unset (the tests), the button is not shown.
    /// </summary>
    internal Action<Guid, Action>? StartClaudeInBackgroundAndOpen { get; init; }

    /// <summary>
    /// Whether a plain Enter in the add box starts Claude on the note it adds (task 64c9eb8f; Petre: "switch enter vs
    /// ctrl+enter"), for the note's workspace and, for a subtask, its parent: the App's
    /// ClaudeTaskActions.EnterStartsClaude, Claude sessions on and a folder for such a task to start in. Where it says no,
    /// Enter only adds, as Ctrl+Enter does, so a note on a workspace with no folder does not open a folder pick list on
    /// every add. Unset (the tests), Enter only adds.
    /// </summary>
    internal Func<Maybe<Guid>, Maybe<Guid>, bool>? EnterStartsClaude { get; init; }

    // What the add box's start runs: the background start when the App gave one, else the line menu's.
    Action<Guid>? AddedTaskStarter => StartClaudeInBackground ?? StartClaude;

    /// <summary>
    /// The add box's "/" list (task 3a872301, SkillCompletion): the Claude Code skills of the folders a task on this
    /// workspace, under this parent, would start in, as the App's SkillCatalog has them. Unset, typing "/" lists nothing.
    /// </summary>
    internal Func<Maybe<Guid>, Maybe<Guid>, Task<IReadOnlyList<SkillChoice>>>? WorkspaceSkills { get; init; }

    /// <summary>
    /// Whether going to a Claude task's session can open anything (task 6a57f59b): the App's ClaudeTaskActions.CanOpen.
    /// Decides between a line menu's Open Claude and Start Claude on this. Unset (the tests), every session counts as openable.
    /// </summary>
    internal Func<TaskItem, bool>? OpensClaudeSession { get; init; }

    /// <summary>"Open in window" (task dca4ebeb): the App's TasksBoard.OpenWindow. Unset, the item is not shown.</summary>
    internal Action<Guid>? OpenTaskWindow { get; init; }

    /// <summary>
    /// "Open in a new workspace" (Deskbar task fdbc8832): the App's TasksBoard.OpenInNewWorkspace, the task's page in a new
    /// throwaway workspace below the one in front. Unset, the item is not shown.
    /// </summary>
    internal Action<Guid>? OpenTaskInNewWorkspace { get; init; }

    /// <summary>
    /// "Own workspace" (Deskbar task 683b662c): the App's TasksBoard.MakeOwnWorkspace, the task's own workspace below its
    /// workspace with its windows moved in, or the one it has gone to. Also the offer chip's click. Unset, neither shows.
    /// </summary>
    internal Action<Guid>? MakeOwnWorkspace { get; init; }

    /// <summary>
    /// The tasks whose line offers a workspace of their own, with the windows counted (Deskbar task 683b662c, the App's
    /// TasksBoard.OwnWorkspaceOffers), asked once per draw. Unset, no line offers one. The bar hands in whether a window
    /// waits on a Parked workspace, from the overview it last drew (ParkedInOverview), so a parked window is not counted
    /// (Deskbar task 56053a5c) and the draw asks Windows nothing.
    /// </summary>
    internal Func<Func<nint, bool>, IReadOnlyDictionary<Guid, int>>? OwnWorkspaceOffers { get; init; }

    /// <summary>
    /// "Open parent" on a subtask's line (task 54b39c4c): the App's TasksBoard.OpenParent, given the parent's id, which
    /// shows the parent in the tasks panel. Unset, the item is not shown.
    /// </summary>
    internal Action<Guid>? OpenParentTask { get; init; }

    // The title, or on the line being edited, the editor in its place.
    UIElement TitleOrEditor(TaskLine line) => editingTask == line.Id && !line.Closing ? TaskEditBox(line) : TextOf(line);

    // Right-click on a line: its menu at the pointer (see the header). Wired by TaskLineButton.
    void WireTaskLineMenu(Button button, TaskLine line) =>
        button.PreviewMouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            OpenTaskLineMenu(line.Id);
        };

    /// <summary>
    /// A line's menu, Edit first, then its one Claude item (Open Claude, or "Start Claude on this" when wired), its flags, Move to workspace… and Close. Internal, and answering the menu, for
    /// the tests. Nothing for a line in its undo window, whose task is closed.
    /// </summary>
    internal ContextMenu? OpenTaskLineMenu(Guid id)
    {
        var line = shownTaskLines.FirstOrDefault(l => l.Id == id);
        if (taskService is null || line is null || line.Closing) return null;
        // The bar as its target, for the bar's screen scaling (OwnMenus.AtPointer; task 4b6cc9a9).
        var menu = OwnMenus.AtPointer(this);
        // Every item but the checkable Important and Urgent wears an icon, the same as the panel's menu (TaskMenuIcons,
        // task e3f94ead): their tick takes the column an icon would.
        menu.Items.Add(TaskMenuItem("Edit", () => BeginTaskEdit(id)).WithIcon(TaskMenuIcons.Edit));
        // OPEN IN WINDOW (task dca4ebeb): the task in a window of its own (the App's TasksBoard.OpenWindow), right after
        // Edit as in the panel's menu. Run once this menu has closed, so the new window is not activated under it.
        if (OpenTaskWindow is { } openWindow)
            menu.Items.Add(TaskMenuItem(TasksWindow.OpenInWindowText, () => Dispatcher.BeginInvoke(() => openWindow(id),
                System.Windows.Threading.DispatcherPriority.Input)).WithIcon(TaskMenuIcons.OpenInWindow));
        // OPEN IN A NEW WORKSPACE (Deskbar task fdbc8832) right after its sibling, as in the panel's menu, and run once this
        // menu has closed for the same reason.
        if (OpenTaskInNewWorkspace is { } inNewWorkspace)
            menu.Items.Add(TaskMenuItem(TasksWindow.OpenInNewWorkspaceText, () => Dispatcher.BeginInvoke(() => inNewWorkspace(id),
                System.Windows.Threading.DispatcherPriority.Input)).WithIcon(TaskMenuIcons.NewWorkspace));
        // OWN WORKSPACE (Deskbar task 683b662c) after it: the task's windows gathered in a workspace of its own below its
        // workspace, kept there until it closes; "Go to own workspace" once it has one. Run once the menu has closed.
        if (MakeOwnWorkspace is { } own)
            menu.Items.Add(TaskMenuItem(line.HasOwnWorkspace ? "Go to own workspace" : OwnWorkspace.MenuText,
                () => Dispatcher.BeginInvoke(() => own(id), System.Windows.Threading.DispatcherPriority.Input))
                .WithIcon(TaskMenuIcons.NewWorkspace));
        // OPEN CLAUDE (task 7f61af2e; Petre: "make it possible to open claude without opening the task first"). A line's
        // single click opens the task in the tasks panel (Ruling 54), so the double-click that reaches the session opened
        // the panel on its first press, and the panel's strip moved every window on the screen on the way. This item is
        // the double-click's go (OnTaskLineGo: its workspace, then its session's window through GoToTask) with no click
        // on the line, so nothing opens first. Only on a Claude task: a note has no session, and its go is the workspace
        // switch a row of the bar already gives. Run once this menu has closed, so the window it brings forward is not
        // brought forward under an open menu.
        // Only while the click can open the session (task 6a57f59b, TaskLine.OpensSession): a session whose worktree was
        // removed or whose transcript is gone gets Start Claude on this below instead, rather than an item that does nothing.
        if (line.Claudes && line.OpensSession)
            menu.Items.Add(TaskMenuItem(TasksWindow.OpenClaudeText, () => Dispatcher.BeginInvoke(() => OnTaskLineGo(line),
                System.Windows.Threading.DispatcherPriority.Input)).WithClaude(hasSession: true));
        // Task 9: handing the task to Claude, right after Edit (the spec, "Where the clicks are"). Run once this menu has
        // closed, as "Move to workspace…" is: it may ask first, and may open a pick list of folders at the pointer, which
        // holds the bar still the way the bar's own menus do.
        // ONE CLAUDE ITEM PER MENU (task b6f068b1; Petre, with a screenshot of both: "open claude and start claude , no
        // need for both"). A task that has a session gets Open Claude above and not this one: Open goes to the session
        // and resumes it when it has ended, which is what he wants from a task Claude already has. A second session on
        // such a task comes from the "Start Claude on this" button in the task's own window (Open in window), which shows
        // once none of its sessions is running (task 9b6275bc), and from `deskbar task start` at any time. The thread's
        // row of buttons has one Claude button too (task 5e02e99f, TasksWindow.ThreadActions).
        else if (StartClaude is { } start)
        {
            menu.Items.Add(TaskMenuItem(TasksWindow.StartClaudeText, () => Dispatcher.BeginInvoke(() =>
            {
                start(id);
            }, System.Windows.Threading.DispatcherPriority.Input)).WithClaude(hasSession: false));
            // START WHEN THERE'S ROOM (Deskbar task a535cefa, Petre's pick B), as in the panel's menu: the same start,
            // waiting its turn for a free slot. On a note only, as there. Left out while the line already says its start
            // waits (the status line ClaudeSessions writes for a queued start), where it would only queue the same start
            // again, and while Petre holds the task, where a start nobody clicked for is refused (ReserveStop.HeldByHand):
            // the panel's menu leaves it out on both through its row's StartsAnyway.
            if (StartWhenRoom is { } whenRoom && !line.Claudes
                && !line.Detail.StartsWith(ClaudeSessions.StartQueuedLine, StringComparison.Ordinal)
                && !ReserveStop.HeldByHand(line.Detail))
                menu.Items.Add(TaskMenuItem(TasksWindow.StartWhenRoomText, () => Dispatcher.BeginInvoke(() =>
                {
                    whenRoom(id);
                }, System.Windows.Threading.DispatcherPriority.Input)).WithIcon(TaskMenuIcons.StartAnyway));
        }
        // SORT IT OUT AGAIN (sort-out session design, step 9): a free task whose sort-out session ended without a hand-off,
        // or whose start failed, gets the short sort-out session again (StartSortOut, the App's ClaudeTaskActions.StartSortOut).
        // Called "Sort it out" on a note no session ever joined (SortOutSession.MenuText, TaskLine.SortOutMenuText).
        // Only where SortOutSession.CanSortOutAgain allows it: never beside an ordinary live session,
        // which the flag would brief as a sort-out session on its next prompt (controller ruling 2 of the sort-out build).
        // Run once this menu has closed, as the Claude items above are. A failure is told by StartSortOut itself.
        if (line.SortOutMenuText is { } sortOutText && StartSortOut is { } sortOut)
            menu.Items.Add(TaskMenuItem(sortOutText, () => Dispatcher.BeginInvoke(() =>
            {
                sortOut(id).ContinueWith(started => { if (started.Result.IsFailure) ClickTrace.Write($"task list: sort-out not started again: {started.Result.Error}"); },
                    TaskContinuationOptions.OnlyOnRanToCompletion);
                RepaintAfterStart();
            }, System.Windows.Threading.DispatcherPriority.Input)).WithClaude(hasSession: false));
        // Subtasks (spec "Making subtasks", Petre's pick A): after "Start Claude on this", the add box with this line's task
        // as the parent, a sibling on a subtask's line. Run once this menu has closed, so the box can take the keyboard.
        menu.Items.Add(TaskMenuItem(AddSubtaskText, () => Dispatcher.BeginInvoke(() => BeginSubtaskAdd(id),
            System.Windows.Threading.DispatcherPriority.Input)).WithIcon(TaskMenuIcons.AddSubtask));
        // REEVALUATE (task 3dd07539), after "Add subtask…" as in the panel's menu (TasksWindow.OpenMenuFor), on a Claude
        // task: its session checks where the task stands and fixes its question, status and status line. A refusal (a
        // closed task) is reported as the bar's other refusals are. Inside the usage reserve it asks first (task 7b445bda);
        // No does nothing.
        if (line.Claudes)
            menu.Items.Add(TaskMenuItem(TasksWindow.ReevaluateText, () =>
            {
                if (GoPastReserve?.Invoke(id, OwnWork.Reevaluate) ?? true) Report(taskService.Reevaluate(id));
            }).WithIcon(TaskMenuIcons.Reevaluate));
        // OPEN PARENT (task 54b39c4c; Petre: "subtask should show its parent and have a way to open the parent easily"):
        // a subtask's line on the bar shows only "↳", so this item reaches the parent, shown in the tasks panel with its
        // thread open, as the panel's own "Open parent" does. Run once this menu has closed, as the items above are.
        if (line.ParentId is { } parentId && OpenParentTask is { } openParent)
            menu.Items.Add(TaskMenuItem(TasksWindow.OpenParentText, () => Dispatcher.BeginInvoke(() => openParent(parentId),
                System.Windows.Threading.DispatcherPriority.Input)).WithIcon(TaskMenuIcons.OpenParent));
        // COPY LINK (task 5016d533): the markdown link that opens this task in Deskbar from a pull request, an issue or
        // anywhere else (TaskLinkClipboard), as the panel's line menu has it.
        menu.Items.Add(TaskMenuItem(TaskLinkClipboard.CopyLinkText, () => TaskLinkClipboard.Copy(id)).WithIcon(TaskMenuIcons.CopyLink));
        menu.Items.Add(new Separator());
        menu.Items.Add(TaskMenuItem("Important", () => taskService?.SetFlag(id, TaskFlag.Important, !line.Important), line.Important));
        menu.Items.Add(TaskMenuItem("Urgent", () => taskService?.SetFlag(id, TaskFlag.Urgent, !line.Urgent), line.Urgent));
        // PRIORITY (Deskbar task 861bbb5a, TaskItem.Priority): checkable like the two flags above, the twin of the page's
        // "Priority" checkbox. Its session then starts and wakes past the queue's holds; a refusal is reported as others are.
        menu.Items.Add(TaskMenuItem(TasksWindow.PriorityText, () =>
        {
            if (taskService is { } service) Report(service.SetPriority(id, !line.Priority));
        }, line.Priority));
        // EVERGREEN (Deskbar task 8e5b3ab2, TaskItem.Evergreen): checkable like Priority, the twin of the page's checkbox. The
        // Close below stays: closing from the menu is how an evergreen task is retired.
        menu.Items.Add(TaskMenuItem(TasksWindow.EvergreenText, () =>
        {
            if (taskService is { } service) Report(service.SetEvergreen(id, !line.Evergreen));
        }, line.Evergreen));
        // The workspace menu is a menu of its own, opened once this one has closed (as the window's "Move to…" does).
        menu.Items.Add(TaskMenuItem("Move to workspace…", () => Dispatcher.BeginInvoke(() => OpenTaskMoveMenu(id, LineButtonOf(id)),
            System.Windows.Threading.DispatcherPriority.Input)).WithIcon(TaskMenuIcons.MoveTo));
        menu.Items.Add(new Separator());
        // Greyed out on a parent with open subtasks (task d73038e1), as on the panel's menu: the board refuses that close
        // (TaskBoard.Close, task 842e1ba4), so the item says why on hover instead of offering the click.
        var close = TaskMenuItem("Close", () => CloseWithUndo(line)).WithIcon(TaskMenuIcons.Close);
        // Only the subtasks its close would not take along hold it (TaskBoard.CloseHeldBy, task a718f630).
        if (taskService.Board.CloseHeldByCount(id) is > 0 and var open)
        {
            close.IsEnabled = false;
            close.ToolTip = TaskViews.CloseSubtasksFirst(open);
            ToolTipService.SetShowOnDisabled(close, true);
        }
        menu.Items.Add(close);
        // MARK DEPLOYED (task 8470d176, phase 2), as on the tasks panel's line menu (TasksWindow.OpenMenuFor): a Done task
        // whose pull request in another repository is merged but not reported running gets its ring filled by hand, with
        // TaskService.MarkedByHand as the evidence. Only while it would change something (TaskService.CanMarkDeployed).
        if (taskService.Board.Tasks.FirstOrDefault(t => t.Id == id) is { } task && taskService.CanMarkDeployed(task))
            menu.Items.Add(TaskMenuItem(TasksWindow.MarkDeployedText, () => Report(taskService.MarkDeployed(id, TaskService.MarkedByHand)))
                .WithIcon(TaskMenuIcons.MarkDeployed));
        HoldFadeWhileOpen(menu);
        TaskLineMenu = menu;
        menu.IsOpen = true;
        return menu;
    }

    internal const string AddSubtaskText = "Add subtask…";

    // A TextBlock header, so an underscore in a word is not read as an access key.
    static MenuItem TaskMenuItem(string text, Action click, bool? isChecked = null)
    {
        var item = new MenuItem { Header = new TextBlock { Text = text } };
        if (isChecked is { } on) item.IsChecked = on;
        item.Click += (_, _) => click();
        return item;
    }

    /// <summary>
    /// Opens the editor on a line (Edit). The bar takes the keyboard, noting first where Petre was typing so it can be
    /// handed back.
    /// </summary>
    internal void BeginTaskEdit(Guid id)
    {
        if (taskService is null || editingTask is not null || shownTaskLines.All(l => l.Id != id)) return;
        var front = ForegroundWindow();
        taskEditReturnTo = IsTypingWindow(front, isFlyout: false) ? front
            : languageTarget != 0 && OnCurrentDesktop(languageTarget) ? languageTarget : 0;
        editingTask = id;
        // Drawn now, whatever would hold a paint back: the editor itself is what holds them from here on.
        PaintTaskList(evenUnderPress: true);
        UpdateFade();
        Activate();
        taskEditBox?.Focus();
    }

    /// <summary>For the tests, and Enter: the editor's text saved through Rename, and the editor closed.</summary>
    internal void SaveTaskEdit()
    {
        if (editingTask is not { } id || taskEditBox is null) return;
        // A refused rename (an empty title) keeps the editor open with what was typed, as the tasks window's editor does
        // (review, Minor 3): Esc is the way out without saving.
        if (taskService?.Rename(id, taskEditBox.Text) is { IsFailure: true } refused)
        {
            ClickTrace.Write($"task list: not renamed: {refused.Error}");
            return;
        }
        EndTaskEdit(handBack: true);
    }

    /// <summary>Closes the editor without saving (Esc, a click away). The keyboard goes back only after Esc.</summary>
    internal void CancelTaskEdit(bool handBack = true) => EndTaskEdit(handBack);

    void EndTaskEdit(bool handBack)
    {
        if (editingTask is null) return;
        editingTask = null;
        taskEditBox = null;
        var back = taskEditReturnTo;
        taskEditReturnTo = 0;
        // What the editor held back is painted now, and the rebuild it deferred is served (Rebuild), and the docked fit
        // pass queued again: it declines to run while the editor is open (review, Minor 5).
        PaintTaskList();
        FlushDeferredRebuild();
        QueueTaskListFit();
        UpdateFade();
        if (handBack && back != 0 && !IsOwnWindow(back) && WindowAlive(back) && OnCurrentDesktop(back)) HandForegroundTo(back);
    }

    // The editor: the whole title, wrapping, taking line breaks (Shift+Enter), in the bar's dark box with the blue edge.
    TextBox TaskEditBox(TaskLine line)
    {
        var box = new TextBox
        {
            Tag = "task-edit-box",
            Text = line.Title,
            FontSize = Text(9.5),
            Foreground = TaskInk,
            Background = Frozen(0xFF, 0x15, 0x16, 0x1A),
            CaretBrush = Brushes.White,
            BorderBrush = TaskPickedEdge,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2, 0, 2, 0),
            Margin = new Thickness(4, 0, 4, 0),
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(box, "Edit task");
        box.Loaded += (_, _) =>
        {
            box.SelectAll();
            box.Focus();
        };
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelTaskEdit();
            }
            else if (TasksWindow.EditorSaves(e.Key, Keyboard.Modifiers))
            {
                e.Handled = true;
                SaveTaskEdit();
            }
        };
        // A click elsewhere abandons the edit; only Enter keeps it. Not a loss of focus caused by the paint that
        // builds this very box.
        box.LostKeyboardFocus += (_, _) =>
        {
            if (ReferenceEquals(taskEditBox, box) && box.IsLoaded) CancelTaskEdit(handBack: false);
        };
        taskEditBox = box;
        return box;
    }
}
