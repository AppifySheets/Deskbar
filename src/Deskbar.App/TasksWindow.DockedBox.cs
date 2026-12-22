using System.Windows;
using System.Windows.Controls;

namespace Deskbar.App;

// THE COMMENT BOX STAYS PUT (the owner, from live use, 2026-11-27: the box was the last thing inside the page's scroller, so it
// scrolled away with the chat). On a task's page, in the panel and in a task window, the comment box is docked at the bottom
// of the page, OUTSIDE the scroller: only the chat above it scrolls, and the page's top row stays where it is. One docked area
// holds what waits at the bottom: the permission card (when one shows) directly above the box, and the box last, with its
// pictures waiting to go with it, which are parts of the box and move with it. The question the task waits on is not docked:
// it is an element of the chat itself, at its own place in time, drawn as a card (TasksWindow.QuestionCard.cs, task 8da39041).
//
// HOW THE BOX GETS THERE, with the smallest change to Thread: Thread calls AddCommentBox where it used to add CommentBox. On a
// page's own thread that builds the very same box (every draft, picture, key and focus rule is CommentBox's and
// untouched: it is registered in commentBoxes as ever) but keeps it aside instead of adding it to the thread; DrawInboxPage
// then asks DockBottom to put it in the page's docked area. Anywhere else, the List's thread and a subtask's thread inside
// a parent's, the box is added to the thread as before.
//
// THE BOX GROWS WITH ITS TEXT up to a third of the page, then scrolls inside itself (the box's own template scrolls; only
// its MaxHeight is set, from the page's height). The chat's scroller takes the rest. A chat that was at its end stays at its
// end when the box grows or shrinks, since the scroller's view changes height: the page follows its newest.
//
// THE SEND BUTTON (the owner: "looks off-centre, low and close to the edge"): the app's theme gives every TextBox a minimum
// height of 32 DIP, sized for an editing box, so a one-line box was taller than the 24 DIP button, which sits at the bottom,
// and looked low with more room above than below. On a page the box has no minimum, so a one-line box is as tall as the
// button and the button is centred, its gap to the right edge the same as to the top and the bottom (the rounded frame's
// padding, 3 DIP, all round); in a taller box it stays at the bottom right with the same gap.
//
// THE CLAUDE BUTTON SITS LEFT OF THE BOX (task 625405cc; the owner: "move the open in claude button to the bottom, where i can
// easily click it if i need to"). Open Claude (or Start Claude on this, its other face) was in the row of buttons at the top
// of the thread, which is inside the scroller: on a long chat, opened at its end, it was a scroll away. On a page it now
// stands beside the docked box (WithClaudeButton), always in view, and the row at the top leaves it out (ThreadActions,
// BoxDocks). The List's thread keeps it in its row, which a capped thread holds in view anyway.
public partial class TasksWindow
{
    /// <summary>The Tag of the page's docked bottom area, for the tests.</summary>
    internal const string DockedAreaTag = "page-docked-bottom";

    /// <summary>The Tag of the frame the docked comment box stands in, for the tests.</summary>
    internal const string DockedBoxTag = "page-docked-box";

    // The box Thread built for the page's own task, waiting for DrawInboxPage to dock it.
    UIElement? dockedBox;
    Guid dockedBoxFor;

    // Whether this task's comment box goes to the page's docked bottom: the thread being built is its own page's. One rule
    // for the box and for the Claude button that stands beside it (ThreadActions leaves the button out of its row then).
    bool BoxDocks(Guid id) => inboxPage == id;

    // Thread's one hook: the box Thread just built goes to the page's bottom on a page's own thread (true: keep it out of the
    // thread), else (false) Thread adds it to the thread as before.
    bool KeepBoxForDock(UIElement box, Guid id)
    {
        if (!BoxDocks(id)) return false;
        // The box of a page has no minimum height and no padding of the theme's (a one-line box was 27 DIP tall, taller than the 24 DIP\r\n        // button, which sat low in it): a one-line box is as tall as the button and the button is centred.
        if (commentBoxes.TryGetValue(id, out var text))
        {
            text.MinHeight = 0;
            text.Padding = new Thickness(0);
            // What is typed reads as the chat above it does (the owner on build 8: "I dont think you made same changes for my
            // chatbox"): the same size, and lines as tall.
            text.FontSize = InboxLook.ChatText;
            TextBlock.SetLineHeight(text, Math.Round(InboxLook.ChatText * 1.5));
        }
        dockedBox = box;
        dockedBoxFor = id;
        return true;
    }

    // The page's docked area: the permission card above the comment box. Inserted right before the scroller, which fills
    // what is left of the page (DockPanel gives its last child the rest).
    void DockBottom(DockPanel dock, TaskRowView row, ScrollViewer scroller)
    {
        var area = new StackPanel { Tag = DockedAreaTag };
        if (PermissionCards(row.Id) is { } cards) area.Children.Add(cards);
        // The MCP servers' checkbox card under Deskbar's start question (Deskbar task 8495fd3e, TasksWindow.McpCard).
        if (McpCard(row.Id) is { } mcp) area.Children.Add(mcp);
        // What Claude is doing now (task e89c5fa8): its to-do list and the working line, just above the box, for a page that
        // follows a session (TasksWindow.Transcript.cs ProgressFor). Collapsed while no turn is under way.
        if (ProgressFor(row.Id) is { } progress) area.Children.Add(progress);
        // His comments Claude has not read yet, under the working line and above the box (Deskbar task a34f181d,
        // TasksWindow.Transcript.cs UNREAD COMMENTS WAIT UNDER THE WORKING LINE): ChatStreamFor took them out of the stream
        // when it drew the page, and they go back into it once Claude has them.
        // At most a quarter of the page, then the list scrolls inside itself: a long pasted log, or a few comments held for
        // hours while the limits are out, must not push the box off the page (review of the branch).
        if (UnreadDockFor(row.Id) is { } unread)
        {
            var room = new ScrollViewer { Content = unread, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
            void Cap() => room.MaxHeight = Math.Max(80, (dock.ActualHeight > 0 ? dock.ActualHeight : InboxPage.ActualHeight) / 4);
            Cap();
            dock.SizeChanged += (_, _) => Cap();
            area.Children.Add(room);
        }
        // The commands run with "Run here" (Deskbar task 385a564c, TasksWindow.PageRuns.cs), just above the box, while
        // the task has any; a run starting or closing redraws the page (PageRunsSignature).
        if (PageRunsFor(row.Id) is { } pageRuns) area.Children.Add(pageRuns);
        TextBox? text = null;
        if (dockedBox is { } box && dockedBoxFor == row.Id)
        {
            commentBoxes.TryGetValue(row.Id, out text);
            // The session's permission mode as a pill at the right end of the box's foot row, on the tick's row (task 423db406,
            // task afeee4ef, TasksWindow.SessionMode.cs). None for a page that follows no session. The box's foot is the one
            // CommentBox registered for this task, never found by its place among the box's children.
            if (ModeLineFor(row.Id) is { } mode && commentFeet.TryGetValue(row.Id, out var foot)) foot.Children.Add(mode);
            // The session's model at the row's left end (task 86347515, TasksWindow.SessionModel.cs), in the place CommentBox
            // keeps with a collapsed Border: the row lays out its first child at the left and its second at the right.
            if (ModelLineFor(row.Id) is { } model && commentFeet.TryGetValue(row.Id, out var modelFoot))
            {
                // The placeholder only: a box drawn again has the pill there already, and ModelLineFor has just taken it out.
                modelFoot.Children.OfType<Border>().ToList().ForEach(modelFoot.Children.Remove);
                modelFoot.Children.Insert(0, model);
            }
            area.Children.Add(new Border
            {
                Tag = DockedBoxTag,
                Padding = new Thickness(10, 6, 10, 8),
                BorderBrush = InboxLook.Hairline,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Child = WithClaudeButton(ClaudeAction(row), box, DockedClaudeExtras(row)),
            });
        }
        dockedBox = null;
        if (area.Children.Count == 0) return;
        DockPanel.SetDock(area, Dock.Bottom);
        // The dock's filling child is the Grid that lays the scroll-to-end button over the scroller (WithScrollToEnd), so
        // the area goes before that Grid; a bare scroller is still found as itself.
        var fill = scroller.Parent is UIElement holder && dock.Children.Contains(holder) ? holder : scroller;
        dock.Children.Insert(dock.Children.IndexOf(fill), area);

        // A third of the page, then the box scrolls inside itself.
        if (text is not null)
        {
            void Limit() => text.MaxHeight = Math.Max(72, (dock.ActualHeight > 0 ? dock.ActualHeight : InboxPage.ActualHeight) / 3);
            Limit();
            dock.SizeChanged += (_, _) => Limit();
        }
        KeepEndInView(scroller);
    }

    // The chat keeps its end in view while the box (or a card, or the working line) changes the room it has. Shared by a task's
    // page (DockBottom) and the manager's (ManagerBoxArea).
    static void KeepEndInView(ScrollViewer scroller) =>
        scroller.ScrollChanged += (_, e) =>
        {
            if (e.ViewportHeightChange == 0 || e.ViewportHeightChange == e.ViewportHeight) return;
            var wasAtEnd = e.VerticalOffset - e.VerticalChange >= e.ExtentHeight - e.ExtentHeightChange - (e.ViewportHeight - e.ViewportHeightChange) - 1;
            if (wasAtEnd) scroller.ScrollToEnd();
        };

    // The docked Claude button's square, the size of the icon buttons in the page's row at the top (ThreadActions).
    const double DockedClaudeSize = 26;

    // The gap from the button's bottom to the box's rounded edge: the send button's own gap inside the box (its frame's
    // 3 DIP padding), so the two buttons stand on one line.
    const double DockedClaudeGap = 3;

    // The comment box with the task's Claude button on its left (task 625405cc), or the box alone when the task has none
    // (a note, a closed task, or no StartClaude wired). The manager's page puts its own Claude button here the same way
    // (task d04cf9f0, ManagerBoxArea): the choice comes in, so both pages draw one button by one rule. Left, as a
    // messenger's extra button sits left of the box, so it is never mistaken for send, which is inside the box at its
    // right end.
    //
    // The button stays level with the box's last line, as send does: the box grows upward with its text (up to a third of
    // the page), and the button follows its bottom edge, 3 DIP above it like send. In a one-line box that centres it. It
    // keys on the box's rounded field, the first part of CommentBox's stack, and not on the whole stack, whose pictures
    // waiting to go with the comment sit under the field and would push the button below it.
    //
    // `beside` (task 36df8809): more of Claude's buttons right after it, on the same line: a task page's Reevaluate, which
    // used to sit in the row at the top of the thread, out of sight on a long chat (Stop went inside the box, by send). They stand in one row with the
    // Claude button, and the row is levelled as the button alone was. With no Claude button they stand there alone.
    UIElement WithClaudeButton(ClaudeChoice? choice, UIElement box, IReadOnlyList<Button>? beside = null)
    {
        // The page's icon button (GlyphButton), so it looks like the row's buttons it came from; its tooltip starts with its
        // words, as theirs do.
        var buttons = (choice is { } claude
                ? [GlyphButton(claude.Icon, claude.Words, claude.Press, $"{claude.Words}: {claude.Tip}", size: DockedClaudeSize, ignoredWhen: ClickIgnored)]
                : Array.Empty<Button>())
            .Concat(beside ?? [])
            .ToList();
        if (buttons.Count == 0) return box;
        // Square icon buttons stand 2 DIP apart, as in the page's other rows of them (ThreadActions).
        buttons.Take(buttons.Count - 1).ToList().ForEach(button => button.Margin = new Thickness(0, 0, 2, 0));
        var group = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        buttons.ForEach(button => group.Children.Add(button));
        var grid = new Grid { Children = { group, box } };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(box, 1);
        void Level(double fieldHeight, double above) =>
            group.Margin = new Thickness(0, Math.Max(0, above + fieldHeight - DockedClaudeGap - DockedClaudeSize), 6, 0);
        if (box is StackPanel { Children.Count: > 0 } stack && stack.Children[0] is FrameworkElement field)
        {
            // Before the first layout: a one-line field (the send button's 24 DIP, its frame's 3 DIP padding and 1 DIP edge).
            Level(24 + 2 * 3 + 2, stack.Margin.Top);
            field.SizeChanged += (_, e) => Level(e.NewSize.Height, stack.Margin.Top);
        }
        return grid;
    }

    // Claude's other button beside the docked box of a task's page (task 36df8809): Reevaluate where Open Claude is offered
    // (task 3dd07539), the rule the thread's row applied to it before it moved here (ThreadActions leaves it out on a task's
    // own page). Stop stood here too for a while; it is inside the box now, right before send (CommentBox, StopInBox), where
    // the owner looked for it.
    IReadOnlyList<Button> DockedClaudeExtras(TaskRowView row) =>
        Actions is not null && OpensClaude(row) && Reevaluates(row)
            ? [GlyphButton("refresh", ReevaluateText, () => Actions?.Reevaluate?.Invoke(row.Id), ReevaluateTip, size: DockedClaudeSize, ignoredWhen: ClickIgnored)]
            : [];
}
