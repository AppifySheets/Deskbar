using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE PAGE'S MENU ACTIONS ON ITS HEADER, AS MANY AS FIT (task 36df8809; Petre, on a screenshot of a task page's open "⋯"
// menu: "bring out some of those buttons outside the three dots", then "a", option A of the mockup at
// https://claude.ai/artifact/BGNviLDUrd2EdoFfup7DtV). A task's page had the back arrow, the state tile, the title and "⋯"
// in its top row, and every action sat in that menu. Now the menu's everyday actions stand in the title row as the
// page's square icon buttons (GlyphButton), right before "⋯", in this order from "⋯" leftwards:
//
//   Close  Snooze  Pin to top (Unpin)  Add subtask  Open in window  Edit  Copy link
//
// That is also the order they are kept in as the page narrows: the strip is a mirrored FitStrip, so the button nearest
// "⋯" goes last. The title's first line keeps PageTitleFloor DIP whatever the strip would like (PageHeadFlow), so a long
// title never starts in a sliver; its later lines run at full width under the strip (task 5046fbdb). Measured on the test board: two buttons at the narrowest panel, six at the default
// 460 DIP, all seven a little wider. Since the panel's × joined "⋯" at the strip's end (task 180e68c0, below) each width
// shows one button fewer: one at the narrowest panel. "⋯" keeps every item, for the buttons left off and for what has no button here:
// Status, Repeat, Assign to, Move to (the workspace chip under the title is the same move), Duplicate of, Related to,
// Goal, Mark deployed and Delete. A button whose action does not apply is left out (no gaps: unlike the List's lines,
// one page has no column for a button to keep its x in).
//
// THE THREAD'S ROW OF BUTTONS FOLLOWS THE HEADER (FollowPageButtons). The page's thread starts with a row of icon buttons
// (ThreadActions: Open in window, Reevaluate, Add subtask), inside the scroller, which opens scrolled to its end, so
// on most pages the row was out of sight. Open in window and Add subtask leave that row while the header shows them, the
// way the List's thread row follows its line (FollowLine); on a page too narrow for them they stay in the row. Reevaluate
// is Claude's button: it left the row for the docked bottom, beside Open Claude (DockBottom). Stop left every thread's
// row for the comment box, right before send (CommentBox, StopInBox; task e58a63c4).
public partial class TasksWindow
{
    /// <summary>Tagged for the tests: the strip of menu actions in a task page's title row, "⋯" last.</summary>
    internal const string PageButtonsTag = "task-page-buttons";

    // The least the page's title keeps beside the strip: a title of two or three short words on a line at 16 DIP.
    internal const double PageTitleFloor = 160;

    // Where the state row under a page's title starts, under the tile; a long title's later lines start there too
    // (PageHeadFlow.TextLeft, task 5046fbdb).
    internal const double PageStateLeft = 36;

    // A page button's slot: GlyphButton's 30 DIP square, "⋯" included, so every slot is a button wide.
    const double PageButtonSlot = 30;

    // The strip of the page now drawn, which its thread's row follows (FollowPageButtons). Set by PageTop, which is built
    // before PageBody draws the thread.
    FitStrip? pageButtons;

    // THE PANEL'S × ON A TASK'S PAGE TOO (task 180e68c0; Petre, on a screenshot of a page's header: "add close to this as
    // well as the list"). The Inbox list's header ends with the × that closes the tasks panel (InboxHeaderOf), but a page
    // takes the header's place, so with a page open the panel could only be closed by going back to the list first, or
    // by Alt+F4. The page's strip now ends "⋯" then the same ×, at the top right corner where the list has it. It is a
    // trailing child of the strip (FitStrip.Tail), so it is never given up as the page narrows; the leading buttons give
    // up one slot for it. A task window's page has no × here: the window has its own title bar, and its own close.
    // The tick before it is a different close: it closes the task, this one closes the panel.
    /// <summary>The name of the × that closes the tasks panel, on the Inbox list's header and on a docked task page.</summary>
    internal const string ClosePanelText = "Close the panel";

    // The × itself, as the list's header makes it.
    Button ClosePanelButton()
    {
        var close = GlyphButton("x", ClosePanelText, () => Actions?.ClosePanel(), "Close the tasks panel");
        close.VerticalAlignment = VerticalAlignment.Top;
        return close;
    }

    // The strip: the actions that apply, in the order they are kept, then "⋯", then the panel's × when there is one.
    // `finishedRow`: the page ends with its own "Close task" (FinishedRow), so the header leaves its Close out rather than
    // offering the same click twice under one name (the review of this change).
    FitStrip PageButtons(TaskRowView row, Button more, bool finishedRow, Button? closePanel)
    {
        var open = row.Status != TaskStatus.Closed && !row.Closing;
        // One button, built by GlyphButton as the page's other icon buttons are. The press gets the button, the anchor of
        // the menu it may open (Snooze).
        Button Make(string icon, string name, string tip, Action<Button> press)
        {
            Button? button = null;
            button = GlyphButton(icon, name, () => press(button!), tip, ignoredWhen: ClickIgnored);
            button.VerticalAlignment = VerticalAlignment.Top;
            return button;
        }
        var buttons = new List<Button>();
        // Close, the tick. On a parent with open subtasks the board refuses the close (task d73038e1), so the button is
        // there but dimmed and dead, the refusal's words on hover, as the menu's held Close is (HeldCloseItem).
        // None on an evergreen task (Deskbar task 8e5b3ab2, TaskItem.Evergreen): it is closed from its menu only.
        if (open && !finishedRow && !row.Evergreen)
        {
            // Done subtasks close with it and hold nothing (TaskRowView.CloseHeldBy, task a718f630).
            var close = Make("checked", CloseTaskText, TaskViews.TickTip(row.Claudes, row.CloseHeldBy, row.ClaudeWorking, carriesDone: row.SubtaskCount > 0), _ => Actions?.Close(row.Id));
            if (row.CloseHeldBy > 0)
            {
                close.IsEnabled = false;
                close.Opacity = 0.4;
                close.ToolTip = TaskViews.CloseSubtasksFirst(row.CloseHeldBy);
                ToolTipService.SetShowOnDisabled(close, true);
            }
            buttons.Add(close);
        }
        // Snooze, the moon: its lengths in a menu under the button, the same items as the "⋯" menu's submenu.
        if (open && Actions?.Snooze is not null)
            buttons.Add(Make("snooze", "Snooze", row.SnoozedUntil is null ? "Snooze: hide it for a while" : "Snoozed: wake it, or snooze it for longer",
                button => OpenSnoozeMenu(row.Id, button)));
        // Pin to top, or Unpin on a pinned task (a closed one too, so a pin left from before it closed can come off), as
        // the menu offers them (task be98c892).
        if (Actions?.PinOnTop is { } pin && !row.Closing && (row.PinnedOnTop || open))
            buttons.Add(row.PinnedOnTop
                ? Make("unpin", UnpinText, "Unpin: take it out of the Pinned section", _ => pin(row.Id, false))
                : Make("pin", PinToTopText, "Pin to top: keep it above every Inbox tab's lines", _ => pin(row.Id, true)));
        // Add subtask: the box opens at the thread's top and the page scrolls to it (BringSubtaskBoxIntoPage). A press while
        // the box is already open leaves it alone, so what was typed in it stays (the List line's rule, LineButtons). Named
        // as the thread row's button, its twin, which FollowPageButtons hides while this one shows.
        if (open && Actions?.SubtaskParent is not null)
            buttons.Add(Make("plus", ThreadAddSubtaskText, "Add subtask under this task", _ =>
            {
                if (subtaskUnder != row.Id) BeginSubtaskAdd(row.Id);
            }));
        // Open in window, not on a task window's own page, which is that window (its menu has no item either).
        if (open && !pageInWindow && Actions?.OpenWindow is { } openWindow)
            buttons.Add(Make("open", OpenInWindowText, "Open in window: read and edit the whole task in a window of its own", _ => openWindow(row.Id)));
        // Open in a new workspace (Deskbar task fdbc8832, Petre's pick "in the task page's header"), on a task window's own
        // page too, where it takes this very window into the new workspace (TasksBoard.OpenInNewWorkspace).
        if (open && Actions?.OpenInNewWorkspace is { } inNewWorkspace)
            buttons.Add(Make("newWorkspace", OpenInNewWorkspaceText, OpenInNewWorkspaceTip, _ => inNewWorkspace(row.Id)));
        // Edit: the title's editor in its place, as F2 opens it. A press while the editor is already open leaves it alone:
        // starting it again would redraw it from the saved title and drop what was typed and pasted (the review of this
        // change; F2 has the same guard).
        if (open)
            buttons.Add(Make("pencil", "Edit", "Edit the title and the description (F2)", _ =>
            {
                if (renaming != row.Id) BeginRename(row.Id);
            }));
        // Copy link: the markdown link that opens the task in Deskbar (task 5016d533), on a closed task too.
        if (!row.Closing)
            buttons.Add(Make("link", TaskLinkClipboard.CopyLinkText, "Copy link: a markdown link that opens this task in Deskbar", _ => TaskLinkClipboard.Copy(row.Id)));

        // "⋯" and the panel's × always show (Tail); the buttons before them fit in what is left.
        var strip = new FitStrip(PageButtonSlot)
        {
            Tag = PageButtonsTag, FromRight = true, VerticalAlignment = VerticalAlignment.Top, Tail = closePanel is null ? 1 : 2,
        };
        buttons.ForEach(button => strip.Children.Add(button));
        strip.Children.Add(more);
        if (closePanel is not null) strip.Children.Add(closePanel);
        pageButtons = strip;
        return strip;
    }

    // The thread's row on a task's page leaves out each button the header's strip shows, and goes once none is left (see
    // the top of this file). Called while the thread is built, and again each time the strip fits a different number of
    // buttons (a resize).
    void FollowPageButtons(WrapPanel actions, FitStrip strip)
    {
        var buttons = actions.Children.OfType<Button>().ToList();
        // Whether the strip shows a button of this name: it is among the first `fitted` children, "⋯" never counted.
        bool Shown(Button button, int fitted) =>
            AutomationProperties.GetName(button) is OpenInWindowText or ThreadAddSubtaskText
            && strip.Children.OfType<Button>().Take(fitted).Any(b => AutomationProperties.GetName(b) == AutomationProperties.GetName(button));
        strip.Fitted.Subscribe(fitted =>
        {
            buttons.ForEach(button => button.Visibility = Shown(button, fitted) ? Visibility.Collapsed : Visibility.Visible);
            actions.Visibility = buttons.Any(button => button.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    // For the tests: how many of the page's menu buttons its header shows now (null with no page drawn).
    internal int? PageButtonsShown => pageButtons?.Shown;
}
