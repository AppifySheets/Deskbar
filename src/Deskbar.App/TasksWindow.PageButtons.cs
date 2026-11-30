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
// "⋯" goes last. The title keeps PageTitleFloor DIP whatever the strip would like (PageTitleRoom), so a long title wraps
// rather than shrinking to a sliver. Measured on the test board: two buttons at the narrowest panel, six at the default
// 460 DIP, all seven a little wider. "⋯" keeps every item, for the buttons left off and for what has no button here:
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

    // A page button's slot: GlyphButton's 30 DIP square, "⋯" included, so every slot is a button wide.
    const double PageButtonSlot = 30;

    // The strip of the page now drawn, which its thread's row follows (FollowPageButtons). Set by PageTop, which is built
    // before PageBody draws the thread.
    FitStrip? pageButtons;

    // The strip: the actions that apply, in the order they are kept, then "⋯".
    // `finishedRow`: the page ends with its own "Close task" (FinishedRow), so the header leaves its Close out rather than
    // offering the same click twice under one name (the review of this change).
    FitStrip PageButtons(TaskRowView row, Button more, bool finishedRow)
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
        if (open && !finishedRow)
        {
            var close = Make("checked", CloseTaskText, TaskViews.TickTip(row.Claudes, row.SubtaskCount, row.ClaudeWorking), _ => Actions?.Close(row.Id));
            if (row.SubtaskCount > 0)
            {
                close.IsEnabled = false;
                close.Opacity = 0.4;
                close.ToolTip = TaskViews.CloseSubtasksFirst(row.SubtaskCount);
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

        var strip = new FitStrip(PageButtonSlot) { Tag = PageButtonsTag, FromRight = true, VerticalAlignment = VerticalAlignment.Top };
        buttons.ForEach(button => strip.Children.Add(button));
        strip.Children.Add(more);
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

/// <summary>
/// Measures its child with <see cref="Room"/> DIP less than it is offered, so what is laid out after it keeps that much
/// (task 36df8809: the page's title beside its strip of buttons, which a DockPanel would otherwise give every DIP the strip
/// asked for).
/// </summary>
internal sealed class PageTitleRoom : Decorator
{
    public double Room { get; init; }

    protected override Size MeasureOverride(Size available)
    {
        if (Child is null) return new Size();
        Child.Measure(new Size(Math.Max(0, available.Width - Room), available.Height));
        return Child.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(finalSize));
        return finalSize;
    }
}
