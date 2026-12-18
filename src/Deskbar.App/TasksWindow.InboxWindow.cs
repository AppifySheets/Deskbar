using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// A TASK'S OWN WINDOW IN THE INBOX LOOK, THE PAGE'S HALF (the task window's page, TaskDetailWindow.Inbox.cs). While the
// Inbox is the chosen view, a task window shows the very page the panel shows for the task: this TasksWindow is made for
// it, never shown, and used only to draw that page. The task window takes its page border (TakePageHost) and puts it in
// its own tree, so what is on screen is the panel's drawing, with the panel's own clicks (every one calls what it calls
// in the panel: the board decides, the page draws), and nothing of the panel's state is shared with it.
//
// What differs from a page in the panel is only what a window has no use for, and all of it is switched by one flag:
//   * no back arrow, and Esc goes nowhere: there is no list behind it (PageTop, InboxBack);
//   * a subtask opens in a window of its own, as it always did in a task window (OpensInOwnWindow);
//   * every comment is whole (ShowPage), where the panel's page cuts a long one short (both show every comment since
//     task 5ee182cf; the earlier-comments fold left to hide here is a subtask thread's, inside the page);
//   * a close can be undone from the page while its six seconds run, and Important and Urgent can be toggled, as the old
//     task window's chips did (WindowStateRow);
//   * "Open in window" is not on the "⋯" menu (it is this window), and "Show in the tasks panel" is (ShapeWindowMenu).
// A page in the panel never sets the flag, so it draws and behaves exactly as before.
public partial class TasksWindow
{
    // Whether this is a task window's page (ShowPage sets it, once, and nothing clears it: the window is made for this).
    bool pageInWindow;

    // No window problem line is handed over any more: it existed so the header could list the open subtasks under a
    // refused close (task 2106492b), and since task f44b6ce4 the header lists every subtask whatever is refused
    // (SubtaskShelfOnPage). The refusal's words stay on the window's own line (TaskDetailWindow.InboxProblem).

    /// <summary>For the tests: whether this window is only the renderer of a task window's page.</summary>
    internal bool PageInWindow => pageInWindow;

    /// <summary>
    /// Draws the task's page from a view of that one task (TasksBoard.WithInboxPage), and again on every change. The page is
    /// the task's, whatever else the view says; its thread is whole: the earlier comments unfolded and every comment in full,
    /// as a task window always showed it (the panel's page shows every comment too since task 5ee182cf, but cuts a long one
    /// short). The earlier comments are unfolded here for a subtask's thread inside the page, which still folds them.
    /// </summary>
    internal void ShowPage(TasksView view, Guid id)
    {
        pageInWindow = true;
        inboxPage = id;
        if (view.Groups.SelectMany(g => g.Rows).FirstOrDefault(r => r.Id == id) is { } row)
        {
            earlierOpen.Add(id);
            row.Comments.ToList().ForEach(c => longOpen.Add(c.Id));
        }
        // The folds are hidden by Draw, right after a draw that rebuilt the page (task 92d09116), not here: this runs for
        // every open task window on every change of the board, and most of those calls draw nothing.
        Present(view);
    }

    // The two folds a page's thread has for the panel's narrow column: "N earlier comments" (here open, so it would read
    // "Hide N earlier comments") and a long comment's "Show less". A window shows the whole thread, so neither is offered;
    // folded, they would only be opened again by the next update. Found by their names, which the thread gives them.
    //
    // ONLY AFTER A DRAW THAT REBUILT THE PAGE (Deskbar task 92d09116, "investigate memory usage"). It used to run on every
    // ShowPage, so every task change anywhere (a session's status line, comments marked read) walked the whole logical tree
    // of every open task window, even when the window drew nothing. Measured on 2.6.201 with six task windows open: those
    // walks were about a seventh of everything the app allocated, at about 170 MB a second in all. A page that drew
    // nothing still has the buttons it collapsed last time, so there is nothing to hide. Draw calls this after DrawRows,
    // which also covers a draw that was held (MustWait) and came later through Flush.
    void HideThreadFolds()
    {
        if (InboxPage.Child is not { } content) return;
        Descendants(content).OfType<Button>().Where(b => AutomationProperties.GetName(b) is "Earlier comments" or "Show less").ToList()
            .ForEach(b => b.Visibility = Visibility.Collapsed);
    }

    // Every logical descendant of `node`, each element before its own children, children in their order (KeysCard reads the
    // texts in this order). An explicit stack rather than the recursive SelectMany/Prepend it replaces (task 92d09116):
    // that nested one iterator per level, so each element cost work in proportion to its depth, and a task page's thread
    // is thousands of elements deep in places. This visits each element once.
    static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        var pending = new Stack<DependencyObject>(ChildrenOf(node).Reverse());
        while (pending.Count > 0)
        {
            var next = pending.Pop();
            yield return next;
            // Pushed last-first, so the first child comes off the stack first.
            ChildrenOf(next).Reverse().ToList().ForEach(pending.Push);
        }
    }

    static IEnumerable<DependencyObject> ChildrenOf(DependencyObject node) => LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>();

    /// <summary>
    /// The page's border, taken out of this window's tree to be put in the task window's. The page draws into it, whoever
    /// holds it, and lays itself out on it (DrawInboxPage), so it works wherever it stands.
    /// </summary>
    internal Border TakePageHost()
    {
        if (InboxPage.Parent is Panel parent) parent.Children.Remove(InboxPage);
        return InboxPage;
    }

    /// <summary>What a comment typed before the page took over goes on from: the box's text, as a redraw would restore it.</summary>
    internal void SeedDraft(Guid id, string text) => drafts[id] = text;

    /// <summary>A release of the mouse on the page: what a press held back is drawn (the panel's window does this itself).</summary>
    internal void FlushHeld() => Flush();

    /// <summary>
    /// A key in the task window while its page shows, whether the page took it: Esc undoes the innermost thing (an editor, a
    /// comment edit, the subtask box) and goes nowhere else, F2 edits the page's task. Ctrl+F is not the page's: no search
    /// box is on it.
    /// </summary>
    internal bool PressInWindow(Key key, ModifierKeys modifiers) =>
        (key == Key.Escape && Escape()) || (key == Key.F2 && EditSelected());

    /// <summary>The board's own "Show in the tasks panel" (the page's copy of the actions sends ShowTask to a window).</summary>
    internal Action<Guid>? ShowInPanel { get; set; }

    internal const string UndoText = "Undo";
    internal const string ImportantText = "Important";
    internal const string UrgentText = "Urgent";
    internal const string PriorityText = "Priority";
    internal const string EvergreenText = "Evergreen";

    /// <summary>The green of an evergreen task's ticked checkbox (Deskbar task 8e5b3ab2).</summary>
    internal static readonly Brush EvergreenInk = Frozen(0xFF, 0x5F, 0xC2, 0x8A);

    /// <summary>The orange of a priority task (Deskbar task 861bbb5a): the page's ticked checkbox and the line's arrow.</summary>
    internal static readonly Brush PriorityInk = Frozen(0xFF, 0xFF, 0x9F, 0x6E);
    internal const string ShowInPanelText = "Show in the tasks panel";

    /// <summary>The window menu's "Go to its workspace" for a task without a session (the old task window had it).</summary>
    internal const string GoToWorkspaceText = "Go to its workspace";

    // WHAT THE OLD TASK WINDOW'S HEADER DID AND THE PAGE DOES NOT: Undo while a close can still be undone (the page is not
    // left when its task closes, as the panel's is: the window shows the task until it is gone), and the Important and Urgent
    // toggles. After the state's words and the pull requests, in the page's second row (PageTop). Each calls what the old
    // window's chip called (Actions.Undo, Actions.SetFlag). A toggle says its state in words and a mark, not in colour alone.
    IEnumerable<UIElement> WindowStateRow(TaskRowView row)
    {
        if (row.Closing)
        {
            var undo = InboxButton(Text(UndoText, 12, InboxLook.Ink, FontWeights.SemiBold), UndoText, () => Actions?.Undo(row.Id),
                new Thickness(10, 2, 10, 2), InboxLook.Raised, 12, InboxLook.StrongLine, DoubleClickIgnored);
            undo.ToolTip = "Undo the close";
            undo.Margin = new Thickness(0, 0, 8, 4);
            yield return undo;
        }
        foreach (var (flag, name, on) in new[] { (TaskFlag.Important, ImportantText, row.Important), (TaskFlag.Urgent, UrgentText, row.Urgent) })
        {
            var face = new StackPanel { Orientation = Orientation.Horizontal };
            if (on) face.Children.Add(InboxMarks.Icon("checked", 12, InboxLook.Ink, InboxLook.Raised));
            face.Children.Add(Text(name, 12, on ? InboxLook.Ink : InboxLook.Ink3, on ? FontWeights.SemiBold : FontWeights.Normal,
                new Thickness(on ? 4 : 0, 0, 0, 0)));
            var toggle = InboxButton(face, name, () => Actions?.SetFlag(row.Id, flag, !on), new Thickness(10, 2, 10, 2),
                on ? InboxLook.Raised : Brushes.Transparent, 12, InboxLook.StrongLine, ClickIgnored);
            toggle.ToolTip = on ? $"Clear {name.ToLowerInvariant()}" : $"Mark {name.ToLowerInvariant()}";
            toggle.Margin = new Thickness(0, 0, 6, 4);
            yield return toggle;
        }
    }

    // THE PRIORITY CHECKBOX (Deskbar task 861bbb5a, TaskItem.Priority; Petre: "add a checkbox at the top"). The first thing
    // in the page's second row, in the panel and in a task's own window alike (PageTop), as the approved mockup has it:
    // ticked, a filled orange chip with a tick and the word; unticked, the word in the row's quiet ink on a hairline, as
    // the window's Important and Urgent toggles are. A click flips it (Actions.SetPriority). It says what it does on hover,
    // since the word alone does not tell that the session then skips the queue. None on a closed task that is not marked,
    // which has nothing to start; a marked one keeps it, so the mark can still be taken off. None without the action.
    UIElement? PriorityToggle(TaskRowView row)
    {
        if (Actions?.SetPriority is not { } set || (!row.Priority && (row.Closing || row.Status == TaskStatus.Closed))) return null;
        var on = row.Priority;
        var face = new StackPanel { Orientation = Orientation.Horizontal };
        if (on) face.Children.Add(InboxMarks.Icon("checked", 12, InboxLook.Background, PriorityInk));
        face.Children.Add(Text(PriorityText, 12, on ? InboxLook.Background : InboxLook.Ink3, on ? FontWeights.SemiBold : FontWeights.Normal,
            new Thickness(on ? 4 : 0, 0, 0, 0)));
        var toggle = InboxButton(face, PriorityText, () => set(row.Id, !on), new Thickness(10, 2, 10, 2),
            on ? PriorityInk : Brushes.Transparent, 12, on ? PriorityInk : InboxLook.StrongLine, ClickIgnored);
        toggle.ToolTip = on
            ? "Priority: this task's session starts and wakes past the queue, the busy machine and the usage reserve, up to 95%. Click to clear"
            : "Make this a priority task: its session starts and wakes past the queue, the busy machine and the usage reserve, up to 95%";
        toggle.Margin = new Thickness(0, 0, 8, 4);
        AutomationProperties.SetItemStatus(toggle, on ? "On" : "Off");
        return toggle;
    }

    // THE EVERGREEN CHECKBOX (Deskbar task 8e5b3ab2, TaskItem.Evergreen; Petre picked "a checkbox beside Priority"). Drawn
    // as PriorityToggle is, right after it, in green: ticked, a filled chip with a tick and the word; unticked, the word on a
    // hairline. A click flips it (Actions.SetEvergreen). Same rule for a closed task: none unless it is still marked.
    UIElement? EvergreenToggle(TaskRowView row)
    {
        if (Actions?.SetEvergreen is not { } set || (!row.Evergreen && (row.Closing || row.Status == TaskStatus.Closed))) return null;
        var on = row.Evergreen;
        var face = new StackPanel { Orientation = Orientation.Horizontal };
        if (on) face.Children.Add(InboxMarks.Icon("checked", 12, InboxLook.Background, EvergreenInk));
        face.Children.Add(Text(EvergreenText, 12, on ? InboxLook.Background : InboxLook.Ink3, on ? FontWeights.SemiBold : FontWeights.Normal,
            new Thickness(on ? 4 : 0, 0, 0, 0)));
        var toggle = InboxButton(face, EvergreenText, () => set(row.Id, !on), new Thickness(10, 2, 10, 2),
            on ? EvergreenInk : Brushes.Transparent, 12, on ? EvergreenInk : InboxLook.StrongLine, ClickIgnored);
        toggle.ToolTip = on
            ? "Evergreen: this task is never done and offers no close but its menu's. Click to clear"
            : "Make this task evergreen: never done, for a standing task you keep sending work to. Close it from its menu";
        toggle.Margin = new Thickness(0, 0, 8, 4);
        AutomationProperties.SetItemStatus(toggle, on ? "On" : "Off");
        return toggle;
    }

    // The "⋯" menu in the window (OpenMenuFor, just before it opens): no "Open in window", the page is that; and the old
    // window's "Show in the tasks panel", before the delete at the end. Does nothing for a page in the panel.
    void ShapeWindowMenu(ContextMenu menu, TaskRowView row)
    {
        if (!pageInWindow) return;
        menu.Items.OfType<MenuItem>().Where(item => item.Header is TextBlock { Text: OpenInWindowText }).ToList()
            .ForEach(item => menu.Items.Remove(item));
        // "Go to its workspace" (tester finding L1): the old window's menu had it for an open task. A task with a session has
        // Open Claude, which goes to the workspace first and then to the session; a note has no such button, so this is the
        // only way from its window to its workspace. Run once the menu has closed, as Open Claude is.
        if (row.Status != TaskStatus.Closed && !row.Closing && !OpensClaude(row) && Actions?.Go is { } go)
            menu.Items.Insert(Math.Max(0, menu.Items.Count - 2), Item(GoToWorkspaceText,
                () => Dispatcher.BeginInvoke(() => go(row.Id), System.Windows.Threading.DispatcherPriority.Input)));
        if (ShowInPanel is { } show)
            menu.Items.Insert(Math.Max(0, menu.Items.Count - 2), Item(ShowInPanelText, () => show(row.Id)));
    }

    // A subtask's line or entry in the window's page: its own window, as the old task window's subtasks always opened.
    bool OpensInOwnWindow(Guid id)
    {
        Actions?.OpenWindow?.Invoke(id);
        return true;
    }
}
