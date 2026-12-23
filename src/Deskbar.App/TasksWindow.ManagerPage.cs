using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE MANAGER'S PAGE IN THE INBOX (task 6c4c067f; spec docs/superpowers/specs/2026-11-28-manager-inbox-page-design.md; the
// owner: "open a manager session in the same way as you open a task in the inbox", and his picks on the mockup: the page
// replaces the docked terminal, "Open in terminal" stays on its menu, no manager line pinned in the list). That menu has
// since given way to the Claude button a task's page has beside its box (task d04cf9f0; the owner: "give the manager
// similar button to invoke the session easily as the tasks have").
//
// The Manager button and the manager line open the manager over the Inbox's list the way a click on a line opens a task's
// page (TasksBoard.ShowManager calls ShowManagerPage). It is drawn by its own small path, not by DrawInboxPage, because a
// task's page is built around a task row (description, question, sessions, subtasks, pull requests, Close) and the manager
// has none of those. What it shares with a task's page, it takes from there unchanged:
//
//   the top     the back arrow (Esc does the same, unless the keyboard is in the box), the manager's violet tile and
//               "Manager"; under them the state in words;
//   the body    the manager's chat: its transcript's messages and steps (the same poll, InboxTranscript, following
//               ManagerSession.PageId, and the same ChatStreamPanel), with the user's page messages as their bubbles
//               (ManagerRecord.Messages, through TasksWindowActions.ManagerMessages), bottom-aligned and held in place
//               through redraws exactly as a task's page is (HeldPlace, SettlePageScroll);
//   the bottom  the comment box of a task's page (CommentBox, keyed by PageId), docked under the scroller; Enter sends
//               through TasksWindowActions.SendToManager (Post), Shift+Enter breaks the line, a refusal keeps the text.
//               Left of it, the Claude button a task's page has there (WithClaudeButton, task d04cf9f0): Open Claude, the
//               manager's own terminal window (TasksWindowActions.OpenManagerTerminal), always in view.
//
// HOW IT IS LEFT: back (to the task page it was opened over, if any, else the list), a click on an Inbox line, a task shown
// from outside (the bar, a link), or another view. While it shows, no task page is open (inboxPage is null), so the
// manager's prompt hook names no "current task" for a line typed in its terminal; a page message carries the task it was
// opened over itself (ManagerSession.PageMessage).
//
// THE MANAGER'S OWN DOCKED PANEL (task 71aae045, the owner: "open the manager session separately from the main tasks, as a
// separate docked panel, as it was done before in the terminal version"). The page above moved out of the Inbox into a
// second TasksWindow made with ManagerOnly set, which TasksBoard.DockManager docks on a strip of its own just inside the
// tasks panel (inside the bar while the panel is closed): the slot the manager's terminal had (ManagerDock). That window
// draws nothing but this page (DrawManagerOnly): no toolbar, no Inbox header or foot, no list. Its top has a
// close × in place of the back arrow (there is nothing to go back to), Esc closes it as the × does unless the box has the
// keyboard with words in it (CloseDockOnEscape, task dcfc8287), its grip resizes its own strip
// (ResizeManagerDock) and Alt+F4 closes only it (CloseManagerDock). The tasks panel's own copy of this code is no longer
// reached (TasksBoard.ShowManager opens the docked window), but stays the fallback for a board with no dock (the tests).
public partial class TasksWindow
{
    // Whether the manager's page is what the Inbox shows, and the task page it was opened over (back returns to it, and a
    // message names it as "the current task").
    bool managerPage;
    Guid? managerFrom;

    /// <summary>
    /// The manager's docked panel (task 71aae045): this window draws only the manager's page. Set once, when the App makes
    /// the second window; the tasks panel's window leaves it false.
    /// </summary>
    internal bool ManagerOnly { get; init; }

    /// <summary>The docked manager's × and its Alt+F4: closes the manager's panel (TasksBoard.HideManager). Set by the board.</summary>
    internal Action? CloseManagerDock { get; set; }

    /// <summary>The docked manager's grip, at the end of a drag: the new width in DIPs (TasksBoard.ResizeManager). Set by the board.</summary>
    internal Action<double>? ResizeManagerDock { get; set; }

    internal const string CloseManagerText = "Close the manager";

    // THE WHOLE DRAW OF THE MANAGER'S DOCKED WINDOW, in DrawRows' place once the per-draw registries are emptied. Every part of
    // the tasks panel's frame is hidden, and the page takes the board: DrawManagerPage shows InboxPage over the rest.
    void DrawManagerOnly()
    {
        Background = InboxLook.Background;
        Board.Background = Background;
        Toolbar.Visibility = Visibility.Collapsed;
        ManagerLineHost.Visibility = Visibility.Collapsed;
        ColumnHeader.Visibility = Visibility.Collapsed;
        StatsScroller.Visibility = Visibility.Collapsed;
        MatrixGrid.Visibility = Visibility.Collapsed;
        matrixShown = false;
        statsShown = false;
        managerPage = true;
        managerFrom = null;
        inboxPage = null;
        Headers = [];
        Keys = [];
        DrawManagerPage();
    }

    // The docked window's redraw signature: only what its page draws (the view's tasks are not on it).
    // With the page's Run here runs (Deskbar task e9aff00f), so a merge loop starting or closing redraws the docked page.
    string ManagerOnlySignature() => "manager-only" + ManagerPageSignature() + PageRunsSignature;

    internal const string ManagerPageTag = "manager-page";
    internal const string ManagerPlaceholder = "Message the manager…";
    internal const string ManagerClaudeTip = "Go to the manager's Claude session in its own window, starting it first if none runs today";
    internal const string NoManagerYetText = "No assistant yet today: send a message to start it.";

    internal const string ManagerCompactTip =
        "Compact: summarise the manager's conversation and go on from the summary, as /compact does, so its next wake reads far fewer tokens";

    internal const string ManagerInspectTip =
        "Inspect: Deskbar looks over every open task for what is wrong (a message held for a slot, a session stuck in a turn, merged work nobody finished, a red main nobody fixes) and hands the findings to the manager to act on";

    internal const string ManagerClearTip =
        "Clear: clear the manager's conversation and start it afresh, as /clear does. It reads the board again, and this page's chat starts empty";

    /// <summary>Whether the manager's page is drawn right now (TasksBoard.ManagerPageInFront, the tests).</summary>
    internal bool ManagerPageShown => managerPage && InboxPage.Visibility == Visibility.Visible;

    /// <summary>For the tests: the manager page's message box.</summary>
    internal TextBox? ManagerBox => CommentBoxOf(ManagerSession.PageId);

    /// <summary>
    /// Opens the manager's page over the Inbox (TasksBoard.ShowManager, after it put the panel on the Inbox). A task page
    /// open now is remembered for back; the list's scroll place is kept as a task page keeps it. Drawn by the redraw that
    /// follows (the board's Refresh).
    /// </summary>
    internal void ShowManagerPage()
    {
        if (!managerPage)
        {
            managerFrom = inboxPage;
            if (inboxPage is null) inboxListOffset = Scroller.VerticalOffset;
            // The task page's poll and stream end here (review of task 6c4c067f): left running, the manager's first items
            // would land in that task's stream until the manager's page had one of its own.
            StopTranscript();
        }
        managerPage = true;
        // As a task's page opened from the list (OpenInboxPage): its empty search row starts hidden.
        inboxSearchOpen = false;
        inboxPage = null;
        inboxPageStack.Clear();
        // Drawn now only while the Inbox already shows: a draw of a List view left over from before the board's switch would
        // leave the Inbox (PaintInboxChrome) and with it this page. The board's Refresh after this draws it either way.
        if (latest?.Inbox is not null) RedrawInbox();
    }

    // The flags only: the caller draws (a line's click, a show from outside, the view leaving the Inbox).
    void LeaveManagerPage()
    {
        managerPage = false;
        managerFrom = null;
    }

    // Back: to the task page it was opened over while that task's thread is still open, else to the list where it was.
    void BackFromManager()
    {
        var from = managerFrom;
        LeaveManagerPage();
        StopTranscript();
        inboxPage = from;
        RedrawInbox();
        if (from is null) RestoreListOffset();
    }

    // Esc on the manager's page (InboxBack): back, unless the keyboard is in the box with text in it, where Esc is the box's.
    // The page opens with the keyboard in its empty box (TasksWindow.PageFocus.cs), and one Esc still goes back from there.
    bool ManagerBack()
    {
        // An undocked assistant is an ordinary window: Esc leaves it open, as it does a task's own window.
        if (Undocked) return false;
        if (ManagerOnly) return CloseDockOnEscape();
        if (!managerPage || latest?.Inbox is null) return false;
        if (PageBoxKeepsEscape()) return false;
        BackFromManager();
        return true;
    }

    // ESC CLOSES THE DOCKED MANAGER (task dcfc8287, the owner: "esc in manager window should close it"). The docked window has
    // no list to go back to, so Esc does what its × does (CloseManagerDock, TasksBoard.HideManager): the panel hides, its
    // strip gives the space back to the windows, and the saved state says closed. The earlier ruling (task 71aae045) left Esc
    // untaken here for fear of closing the panel by accident; the owner asked for the close. The guard that stays is the one
    // a task page has: while the keyboard is in the box with words in it, Esc is the box's and the panel stays, so a stray Esc
    // mid-message hides nothing. With the keyboard elsewhere on the page (chat text selected, a step unfolded) Esc does
    // close it, words or not; nothing is lost, since the draft is kept (drafts) and the box shows it on the next open. The page opens with the keyboard in its EMPTY box, so one Esc closes it straight after
    // opening. Everything Escape() undoes first (an edit, a skill list) still goes first: this is reached only after them.
    // Untaken (false) when the board wired no close, so the key is left alone rather than eaten.
    bool CloseDockOnEscape()
    {
        if (PageBoxKeepsEscape() || CloseManagerDock is not { } close) return false;
        close();
        return true;
    }

    // Part of the redraw signature while the page shows: the user's messages (a send changes only them).
    // The poll's source too: the manager starting, stopping or being replaced changes the state words and the stream.
    // The manager's permission questions are part of it (task 1e8c8b98), so a card comes and goes with its question.
    string ManagerPageSignature() =>
        !managerPage ? ""
        // The shown assistant's name too (step 2, review finding): two assistants with no record today read alike otherwise,
        // and the page would keep the first one's title while sends go to the second.
        : $"|manager|{Actions?.ManagerName?.Invoke()}|{managerFrom}|{transcript?.Source.Kind}|{transcript?.Source.SessionId}|"
          + (Actions?.ManagerMessages?.Invoke() is { } messages ? $"{messages.Count}{messages.LastOrDefault()?.Id}" : "")
          + PermissionSignature(ManagerSession.PageId)
          + $"|room:{Actions?.ManagerMakesRoom?.Invoke()}|undocks:{Actions?.CanUndockManager?.Invoke()}";

    // The page, drawn in DrawInbox's place for a task's page.
    void DrawManagerPage()
    {
        Scroller.Visibility = Visibility.Collapsed;
        EmptyText.Visibility = Visibility.Collapsed;
        InboxHeader.Visibility = Visibility.Collapsed;
        InboxFooter.Visibility = Visibility.Collapsed;
        InboxPage.Visibility = Visibility.Visible;
        var id = ManagerSession.PageId;
        var hold = HeldPlace(id);
        FollowTranscript(id);
        var dock = new DockPanel { LastChildFill = true, Tag = ManagerPageTag };
        var top = ManagerPageTop();
        DockPanel.SetDock(top, Dock.Top);
        dock.Children.Add(top);
        var body = ManagerPageBody();
        body.VerticalAlignment = VerticalAlignment.Bottom;
        pageScroller = new FastScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Content = body,
        };
        // The docked bottom: the working line (while the manager is in a turn) and the box (only where a message can go, the
        // App wired SendToManager). Docked before the scroller, which fills the rest.
        if (ManagerBoxArea(pageScroller) is { } area)
        {
            DockPanel.SetDock(area, Dock.Bottom);
            dock.Children.Add(area);
        }
        // With its scroll-to-end button laid over it, as a task's page has (TasksWindow.ScrollToEnd.cs, task 6230c46b).
        dock.Children.Add(WithScrollToEnd(pageScroller));
        InboxPage.Child = dock;
        SettlePageScroll(pageScroller, id, hold);
    }

    UIElement ManagerPageTop()
    {
        var first = new DockPanel { LastChildFill = true };
        // Undocked (Deskbar task 1aae707f): Windows' title bar has the ×, and Dock stands in its place on the page.
        if (Undocked)
        {
            if (Actions?.DockManager is { } dockIt) AddRight(first, DockingButton("dock", DockManagerText, dockIt, DockManagerTip));
        }
        // In the docked window (ManagerOnly) a close × at the far right instead: there is no list to go back to.
        else if (ManagerOnly)
        {
            // The tooltip names Esc as the back arrow's does ("Back (Esc)"): Esc closes the panel too (CloseDockOnEscape).
            var close = GlyphButton("x", CloseManagerText, () => CloseManagerDock?.Invoke(), CloseManagerText + " (Esc)");
            close.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(close, Dock.Right);
            first.Children.Add(close);
            if (Actions is { UndockManager: { } undockIt } && Actions.CanUndockManager?.Invoke() == true)
                AddRight(first, DockingButton("open", UndockManagerText, undockIt, UndockManagerTip));
        }
        else
        {
            var back = GlyphButton("back", InboxPageBackText, BackFromManager, "Back (Esc)");
            DockPanel.SetDock(back, Dock.Left);
            first.Children.Add(back);
        }
        // CLEAR AND COMPACT (task 3cd6deba; the owner: "add the clear and compact buttons to the sessions, including the
        // manager"): the two buttons a task's session line has, at the right of the title line (left of the docked
        // window's ×), once today's manager has a conversation (its transcript is there, running or asleep). Compact is
        // /compact on it; Clear starts a new manager for today in its place (ManagerActions.Compact and Clear have how).
        if (transcript?.Source.Kind is ChatSourceKind.Live or ChatSourceKind.Ended)
        {
            if (Actions?.ClearManager is { } clear)
                AddRight(first, Small(ClearSessionText, "Clear the manager", () => clear(), ManagerClearTip));
            if (Actions?.CompactManager is { } compact)
                AddRight(first, Small(CompactSessionText, "Compact the manager", () => compact(), ManagerCompactTip));
            // THE TASK INSPECTOR ON DEMAND (task 9a61011a: "a button or menu item in Deskbar to run it on demand when
            // something looks off"): wakes the manager with what Deskbar finds wrong across the board (ManagerActions.Inspect).
            if (Actions?.InspectManager is { } inspect)
                AddRight(first, Small("Inspect", "Inspect the tasks", () => inspect(), ManagerInspectTip));
        }
        // The manager's violet tile, in the place a task's state mark has (ManagerLook: the colours of its line and window).
        var tile = new Border
        {
            Tag = InboxMarkTag, Width = 28, Height = 28, CornerRadius = new CornerRadius(9), Background = ManagerLook.ChipFill,
            BorderBrush = ManagerLook.Stripe, BorderThickness = new Thickness(1),
            Margin = new Thickness(4, 1, 10, 0), VerticalAlignment = VerticalAlignment.Top, ToolTip = "The manager",
            Child = Centred(new TextBlock { Text = "✳", FontSize = 14, Foreground = ManagerLook.Stripe }),
        };
        DockPanel.SetDock(tile, Dock.Left);
        first.Children.Add(tile);
        first.Children.Add(new TextBlock
        {
            Tag = TitleTag,
            // The shown project's assistant by name (step 2 of the project assistant design), "Manager" in a rig without one.
            Text = Actions?.ManagerName?.Invoke() ?? "Manager",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = ManagerLook.TitleInk,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 3, 4, 0),
        });
        var words = Text(ManagerStateWords(), 12, InboxLook.Ink2, FontWeights.SemiBold, new Thickness(36, 6, 0, 4));
        AutomationProperties.SetName(words, "State");
        // The state line, with the docked window's "Make room" box at its right (task 4c4a78ce), where the title line has
        // no room left at the panel's narrowest width (Clear, Compact and the × are there). The words fill what is left.
        var second = new DockPanel { LastChildFill = true };
        if (MakeRoomBox() is { } box)
        {
            DockPanel.SetDock(box, Dock.Right);
            second.Children.Add(box);
        }
        second.Children.Add(words);
        return new Border
        {
            Padding = new Thickness(8, 10, 10, 6),
            BorderBrush = InboxLook.Hairline,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new StackPanel { Children = { first, second } },
        };
    }

    internal const string UndockManagerText = "Undock";
    internal const string DockManagerText = "Dock";

    internal const string UndockManagerTip =
        "Undock: move this assistant to a window of its own, so another project's can open beside it";

    internal const string DockManagerTip =
        "Dock: put this assistant back in the panel beside the tasks, in place of any other there";

    // Undock and Dock, the same square button in the same corner of the page.
    Button DockingButton(string icon, string name, Action press, string tip)
    {
        var button = GlyphButton(icon, name, press, tip);
        button.VerticalAlignment = VerticalAlignment.Top;
        return button;
    }

    internal const string MakeRoomText = "Make room";

    internal const string MakeRoomOnTip =
        "Other windows make room for the manager: maximized and new windows keep clear of it, and windows under it move aside. Untick to have it lie over them instead";

    internal const string MakeRoomOffTip =
        "The manager lies over the windows on this edge, which keep their size. Tick to have other windows make room for it instead";

    /// <summary>For the tests: whether the docked page's "Make room" box is drawn ticked, or null when it is not drawn.</summary>
    internal bool? MakeRoomOn { get; private set; }

    // "MAKE ROOM" (task 4c4a78ce, the owner: "manager should have a checkbox for whether it's on top of other windows or has
    // other windows readjust their sizes; it should be off by default, meaning it should cover the windows, not have them
    // resize"). Unticked, the default, the docked manager covers the windows on its edge; ticked, it reserves its strip and
    // the windows readjust (TasksPanel.SetReserves has both). Only in the docked window, the one thing it is about, and drawn
    // as the toolbar's "Subtasks" box is, a Flat chip with the icon font's box rather than a stock CheckBox, for the reason
    // given there (a light Windows theme would draw a stock one light on this dark page).
    Button? MakeRoomBox()
    {
        MakeRoomOn = null;
        if (!ManagerOnly || Actions?.ManagerMakesRoom is not { } read || Actions.SetManagerMakesRoom is not { } set) return null;
        var on = read();
        MakeRoomOn = on;
        var box = Flat(CheckContent(on, MakeRoomText), MakeRoomText, () => set(!on), new Thickness(6, 2, 8, 2));
        Picked(box, on);
        box.VerticalAlignment = VerticalAlignment.Center;
        box.Margin = new Thickness(6, 2, 0, 0);
        box.ToolTip = on ? MakeRoomOnTip : MakeRoomOffTip;
        AutomationProperties.SetItemStatus(box, on ? "checked" : "unchecked");
        return box;
    }

    // The state under the title, from the transcript the poll chose (it asks the board at every tick, so a manager that
    // started or ended since is told at the next redraw).
    string ManagerStateWords() => transcript?.Source.Kind switch
    {
        ChatSourceKind.Live => "Today's assistant is running",
        ChatSourceKind.Ended => "Today's assistant is asleep: a message wakes it",
        ChatSourceKind.Expired => "Today's assistant's record has expired",
        _ => (Actions?.ManagerMessages?.Invoke().Count ?? 0) == 0 ? NoManagerYetText : "Starting the assistant…",
    };

    // THE MANAGER'S CLAUDE BUTTON (task d04cf9f0): the button a task's page has left of its box, same picture, same words,
    // same place, so the manager's session is one click away as a task's is. It replaced the "⋯" menu whose one item,
    // "Open in terminal", did the same thing two clicks deep (task 6c4c067f); keeping both would be the duplicate the owner
    // turned down on a task's thread (task 5e02e99f). Always Open Claude, never Start: ManagerActions.Open attaches to
    // today's manager, resumes it or starts it, so one face covers every state. None when the App wired no terminal.
    ClaudeChoice? ManagerClaude() =>
        Actions?.OpenManagerTerminal is { } open ? new ClaudeChoice("terminal", OpenClaudeText, () => open(), ManagerClaudeTip) : null;

    // The chat: the user's page messages as their bubbles among the transcript's items, in one stream kept across redraws.
    FrameworkElement ManagerPageBody()
    {
        var body = new StackPanel { Margin = new Thickness(10, 8, 10, 10) };
        var messages = Actions?.ManagerMessages?.Invoke() ?? [];
        var views = messages.Select(ViewOf).ToList();
        if (transcript is not { Task: { } followed } poll || followed != ManagerSession.PageId || poll.Source.Kind == ChatSourceKind.None)
        {
            // Nothing to read yet (no manager today, or a copy without transcripts): the messages alone, as a plain chat.
            if (ManagerOnly)
                TraceManagerPage(transcript is null ? $"drawn with {views.Count} messages alone: no transcript poll"
                    : transcript.Task != ManagerSession.PageId ? $"drawn with {views.Count} messages alone: the poll follows {transcript.Task?.ToString() ?? "nothing"}"
                    : $"drawn with {views.Count} messages alone: the manager's chat has no source (no manager today, or not known yet)");
            ChatThread.WithDays(ChatThread.Grouped(views), view => CommentOf(view, ManagerSession.PageId)).ToList().ForEach(e => body.Children.Add(e));
            return body;
        }
        var comments = GroupedInStream(views, poll.Latest?.Items ?? [], earlierFolded: false)
            .Select(c => ("comment:" + c.Id, c.At, CommentOf(c, ManagerSession.PageId))).ToList();
        if (stream is null || streamTask != ManagerSession.PageId)
        {
            stream = new ChatStreamPanel(new ChatStreamDeps((ControlTemplate)FindResource("BareRichTextBox"), LinkOpener(ManagerSession.PageId),
                (content, name, press) =>
                {
                    var button = Flat(content, name, press, new Thickness(0), ClickIgnored);
                    button.Background = Brushes.Transparent;
                    button.Focusable = true;
                    return button;
                }, Now, streamState, Actions?.TaskOf), comments, false);
            streamTask = ManagerSession.PageId;
        }
        else
        {
            if (stream.Parent is Panel old) old.Children.Remove(stream);
            stream.SetComments(comments, false);
        }
        stream.Apply(poll.Latest?.Items ?? [], NoteOf(poll), poll.Source.Kind == ChatSourceKind.Live, poll.Latest?.Progress);
        if (ManagerOnly)
            TraceManagerPage($"drawn with {views.Count} messages in the chat of {poll.Source.Kind} session {poll.Source.SessionId}, "
                + (poll.Latest is { } latest ? $"{latest.Items.Count} items read so far" : "nothing read yet"));
        body.Children.Add(stream);
        return body;
    }

    // THE DOCKED PAGE'S TRACE (Deskbar task f5010c42; the owner after a restart: "i see this every time i restart deskbar in
    // the manager session", a page with his messages and none of the manager's replies). Which way the page was drawn: the
    // messages alone (and why), or inside the manager's chat with how much of it was read. One line each time that answer
    // changes, so a page left drawn the wrong way shows as its last line, beside the poll's own lines (InboxTranscript).
    string? managerPageTraced;

    void TraceManagerPage(string line)
    {
        if (line == managerPageTraced) return;
        managerPageTraced = line;
        TraceLine("manager page: " + line);
    }

    // One page message as the user's comment in the chat (TasksBoard.CommentView's shape, for "you"). One Deskbar wrote
    // (Deskbar task e9aff00f: the merge loop's card and its run's reply) is Deskbar's bubble: Asks keeps it a bubble,
    // not a centred event line, so its command block has room for Run here.
    TaskCommentView ViewOf(ManagerMessage message)
    {
        var at = message.At.ToLocalTime();
        var today = Now().ToLocalTime().Date;
        return new TaskCommentView(message.Id, message.FromDeskbar ? "Deskbar" : "you", false, today == at.Date ? at.ToString("HH:mm") : at.ToString("d MMM HH:mm"), message.Text)
        {
            Who = message.FromDeskbar ? CommentAuthor.Deskbar : CommentAuthor.You,
            Asks = message.FromDeskbar,
            Time = at.ToString("HH:mm"),
            Day = at.Date == today ? "Today" : at.Date == today.AddDays(-1) ? "Yesterday" : at.ToString("d MMM"),
            FullWhen = at.ToString("d MMM yyyy HH:mm"),
            At = message.At,
        };
    }

    // The area docked under the chat, built as DockBottom builds a task page's:
    //   * THE WORKING LINE AND TO-DO CARD (task 0ee8fd8a; the owner: "manager working should show as do the regular tasks"):
    //     the same ChatProgressPanel a task's page docks (ProgressFor, task e89c5fa8), fed by the same poll, so while the
    //     manager is in a turn the page says "Working", what is running, the turn's clock and tokens, and its plan. It was
    //     left off this page when it was built for tasks, so the manager's page showed a finished-looking chat while it worked.
    //   * THE BOX: a task page's comment box (CommentBox) keyed by PageId, styled as KeepBoxForDock styles a page's (no
    //     minimum height, the chat's text size), in the same frame DockBottom puts a task's box in, with the manager's Claude
    //     button on its left as a task's has (WithClaudeButton). Only where a message can go (the App wired SendToManager).
    //   * THE PERMISSION CARDS (task 1e8c8b98): the manager's permission questions (a paused auto mode's since task
    //     01e576f8, every command off its allow list before that) are drawn here as a task's page draws its session's
    //     (PermissionCards, DockBottom's order: the cards first, then the working line and the box).
    // Null when none applies (no question, no transcript to follow and no box).
    StackPanel? ManagerBoxArea(ScrollViewer scroller)
    {
        var area = new StackPanel { Tag = DockedAreaTag };
        if (PermissionCards(ManagerSession.PageId) is { } cards) area.Children.Add(cards);
        if (ProgressFor(ManagerSession.PageId) is { } progress) area.Children.Add(progress);
        // The merge loop's Run here run (Deskbar task e9aff00f), above the box as a task page's runs are (DockBottom).
        if (PageRunsFor(ManagerRunsPage) is { } pageRuns) area.Children.Add(pageRuns);
        if (Actions?.SendToManager is not null)
        {
            var box = WithClaudeButton(ManagerClaude(), CommentBox(ManagerSession.PageId));
            if (commentBoxes.TryGetValue(ManagerSession.PageId, out var text))
            {
                text.MinHeight = 0;
                text.Padding = new Thickness(0);
                text.FontSize = InboxLook.ChatText;
                TextBlock.SetLineHeight(text, Math.Round(InboxLook.ChatText * 1.5));
            }
            area.Children.Add(new Border
            {
                Tag = DockedBoxTag,
                Padding = new Thickness(10, 6, 10, 8),
                BorderBrush = InboxLook.Hairline,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Child = box,
            });
        }
        if (area.Children.Count == 0) return null;
        // The working line comes and goes with each turn and takes room from the chat: a chat at its end stays at its end.
        KeepEndInView(scroller);
        return area;
    }

    // Post's road for the manager's box: the text to the manager, with the task page it was opened over. In the docked
    // window managerFrom is always null, and the board names the task page open in the tasks panel at the moment of sending.
    bool SendToManager(string text) => Actions?.SendToManager?.Invoke(text, managerFrom).IsSuccess ?? false;
}
