using CSharpFunctionalExtensions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// AN INBOX TASK'S PAGE (Deskbar task 740a2231, slice 1; spec "The page"; the mockup's chat view). A click on an Inbox line
// opens the task as a page over the list, the way a messenger opens a chat, instead of unfolding its thread inside the
// list. On the board it is the same as the List's click: the task is picked and its thread is open (TasksBoard.OpenPage),
// so the page draws exactly the row the List would draw open, and every part of it is the List's.
//
//   the top     the back arrow (Esc does the same), the state mark, the title (the List's editor in its place while it is
//               edited, F2), the menu's everyday actions as icon buttons, as many as fit (task 36df8809, PageButtons),
//               and "⋯", the line's whole menu; under them the state in words, the workspace chip (the move
//               menu) and the pull requests as links;
//   the body    the refusal reason, the description in full with its pictures, the question in a bubble with an amber
//               edge while the task waits (else the status line in full, its links clickable), then today's thread whole
//               (Thread): its row of buttons (every one: no List line stands above it here to take some away), sessions,
//               subtasks, links, the comments as a chat (ChatThread) and the comment box. It opens scrolled to its end,
//               where the newest comments and the box are, and keeps its place through every redraw;
//   the bottom  for a finished task, "Close task" and "Not done yet…" (the keyboard to the comment box); no "Close
//               task" while a subtask is open, since that close is refused (task d73038e1).
//
// THE PAGE STAYS UNTIL IT IS LEFT (the PM's ruling on 2026-11-26): the arrow or Esc, opening another task, closing or
// deleting its task (the close folds its thread, TasksBoard.Close), or another view. A terminal window coming to the front
// moves the selection and never the page (InboxFollowsSelection). While a page is open, F2 and Esc act on the page's task
// whatever is selected. A subtask in the page opens a page of its own; back returns to its parent's page. That is the
// only way pages stack (the tester's L2): a task shown from outside (the bar, Stats, a task link, Open parent, the
// pipe) replaces the page and clears the stack, so back goes to the list, except when it is the page right under this
// one on the stack ("Open parent" from a subtask's page), which goes back to it. The list's scroll place is the one
// taken when the first page opened.
public partial class TasksWindow
{
    // The task whose page is open, none for the list; the pages it was opened from, for back; where the list was scrolled
    // when the page opened, to go back to the same place; and the page's own scroller with the task it last showed.
    Guid? inboxPage;
    readonly Stack<Guid> inboxPageStack = [];
    double inboxListOffset;
    ScrollViewer? pageScroller;
    Guid? pageScrolledFor;
    // WHERE THE OWNER WANTS THE PAGE (see KeepPlace): kept across redraws, cleared only by his own input or by leaving the page.
    PagePlace? pageHold;

    /// <summary>The place a page was left at: its end (a chat that follows its newest) or an offset from its top.</summary>
    sealed record PagePlace(Guid Task, bool AtEnd, double Offset);

    // The same margin ApplyTranscript uses for "at its end".
    const double PageEndMargin = 24;

    // Whether a scroller at `offset` counts as at its end. Within PageEndMargin of the end, but never more than half of what
    // the page can scroll: a page that scrolls by only a few DIP (a chat that went missing leaves little more than the
    // comments) would otherwise count as at its end even at its very top, so the owner who had scrolled to the top was
    // sent to the bottom once the chat came back (main went red on the test of that case when the comment box's hint line
    // went and gave the page 17 DIP more room, task bc27a308). A page that cannot scroll at all is at its end, so a
    // short chat keeps following its newest.
    internal static bool AtPageEnd(double offset, double scrollable) =>
        offset >= scrollable - Math.Min(PageEndMargin, scrollable / 2);

    internal const string InboxPageBackText = "Back";
    internal const string NotDoneYetText = "Not done yet…";
    internal const string CloseTaskPageText = "Close task";
    internal const string QuestionBubbleTag = "inbox-question";

    /// <summary>For the tests: the task whose page is open, if any.</summary>
    internal Guid? InboxPageShown => inboxPage;

    /// <summary>
    /// The task page the board keeps in its view past every filter (task d5c3b3a9, TaskViews.WithOpenPage): the one open,
    /// or, while the manager's page covers it, the one back returns to (BackFromManager draws the last view, so that view
    /// must still have the task's row, or back would land on the list).
    /// </summary>
    internal Guid? InboxPageToKeep => inboxPage ?? managerFrom;

    /// <summary>For the tests: the page as drawn, null while the list shows.</summary>
    internal UIElement? InboxPageContent => InboxPage.Visibility == Visibility.Visible ? InboxPage.Child : null;

    /// <summary>For the tests: how far the page is scrolled, and how far it could be.</summary>
    internal ScrollViewer? InboxPageScroller => pageScroller;

    internal (double Offset, double Extent) InboxPageScroll => pageScroller is { } s ? (s.VerticalOffset, s.ScrollableHeight) : (0, 0);

    // A line's click: the task picked and its thread open on the board (TasksBoard.OpenPage), and its page open here.
    void OpenInboxPage(Guid id)
    {
        // "OPEN IN WINDOWS" TICKED (task 2d8215a1): the task opens in a window of its own (TasksBoard.OpenWindow) and the
        // panel stays on its list, where it was scrolled, with the line picked. No page is set here, so nothing of the
        // page's state (its stack, the list's kept offset, the search row) changes.
        if (latest?.OpensTasksInWindows == true && Actions?.OpenWindow is { } inWindow)
        {
            Actions.Select?.Invoke(id);
            inWindow(id);
            return;
        }
        // From the list only (the manager's page covers the lines), so the list's place is the one to keep.
        LeaveManagerPage();
        inboxListOffset = Scroller.VerticalOffset;
        inboxPageStack.Clear();
        inboxPage = id;
        // A page opened from the list starts with its empty search row hidden (PaintSearchRow): a Ctrl+F on an earlier
        // page is spent. Cleared here, not when a page is left, because back on the list the row shows either way.
        inboxSearchOpen = false;
        if (Actions?.OpenPage is { } open) open(id);
        else Actions?.Pick(id);
    }

    /// <summary>
    /// The page left open at the last exit, marked as this panel's page before the board redraws (TasksBoard.Restore,
    /// Deskbar task 7328dd4f). Marked first so the board keeps its task in the view past every filter
    /// (TaskViews.WithOpenPage through InboxPageToKeep): at start the session list is not known yet, so the saved Claude
    /// switch would otherwise hide a Claude task and the page would not open. Back goes to the list, at its top.
    /// </summary>
    internal void ReopenPage(Guid id)
    {
        LeaveManagerPage();
        inboxPageStack.Clear();
        inboxListOffset = 0;
        inboxPage = id;
    }

    // The way back: to the parent's page when this one was opened from it, else to the list where it was scrolled. The
    // task's thread is folded on the board, as Esc folds an open line's thread in the List.
    void BackFromPage()
    {
        if (inboxPage is not { } id) return;
        var open = latest is { } view && AllRows(view).Any(r => r.Id == id && r.Expanded);
        if (inboxPageStack.TryPop(out var parent))
        {
            inboxPage = parent;
            if (open) Actions?.ToggleThread(id);
            Actions?.OpenPage?.Invoke(parent);
            RedrawInbox();
            return;
        }
        inboxPage = null;
        if (open) Actions?.ToggleThread(id);
        RedrawInbox();
        RestoreListOffset();
    }

    void RestoreListOffset()
    {
        UpdateLayout();
        Scroller.ScrollToVerticalOffset(inboxListOffset);
        UpdateLayout();
    }

    // A subtask's line in the page's thread (TasksWindow.Line's click): its own page, with back to this one. Outside a
    // page the List's way stands (its thread opens in place).
    bool OpenSubtaskPage(Guid id)
    {
        if (inboxPage is not { } parent || latest?.Inbox is null) return false;
        if (pageInWindow) return OpensInOwnWindow(id);
        inboxPageStack.Push(parent);
        inboxPage = id;
        Actions?.OpenPage?.Invoke(id);
        RedrawInbox();
        return true;
    }

    void LeaveInboxPage()
    {
        LeaveManagerPage();
        inboxPage = null;
        inboxPageStack.Clear();
        pageScroller = null;
        pageScrolledFor = null;
        pageHold = null;
        StopTranscript();
        InboxPage.Child = null;
        InboxPage.Visibility = Visibility.Collapsed;
    }

    // Esc on a page (Escape): back, unless the keyboard is in a comment box with text in it, where Esc is the box's (review
    // M5 of the List). An empty box gives it up, since a page opens with the keyboard in its box (TasksWindow.PageFocus.cs).
    bool InboxBack()
    {
        if (ManagerBack()) return true;
        if (inboxPage is null || latest?.Inbox is null || pageInWindow) return false;
        if (PageBoxKeepsEscape()) return false;
        BackFromPage();
        return true;
    }

    // F2 on a page (EditSelected): the page's task, whatever is selected, when nothing is being edited or typed in already.
    bool InboxEditPage()
    {
        if (inboxPage is not { } id || latest?.Inbox is null || renaming is not null) return false;
        // A comment box with text in it keeps F2 (typing goes on); an empty one gives it up, since a page opens with the
        // keyboard in its box (TasksWindow.PageFocus.cs) and F2 must still rename the page's task from there.
        if (SearchBox.IsKeyboardFocusWithin || subtaskBox?.IsKeyboardFocusWithin == true
            || commentBoxes.Values.Any(box => box.IsKeyboardFocusWithin && box.Text.Length > 0)) return false;
        BeginRename(id);
        return true;
    }

    /// <summary>
    /// A selection from outside the panel's lines (ScrollToSelected and RevealSelected call this): while the Inbox shows it
    /// answers for them. <paramref name="open"/>: an explicit "show this task" (a click on the bar, a Stats line, a task
    /// link, Open parent: TasksBoard.ShowTask), which switches to the task's tab and opens its page. Without it
    /// (RevealSelected: a Claude task's terminal window coming to the front) the task's line is lit and brought into view,
    /// switching to the tab that holds it when need be, and an open page stays as it is (see TERMINAL IN FRONT below).
    /// The panel opening (ScrollToSelected with no thread open) brings the line into view only if it is in the tab on show.
    /// </summary>
    bool InboxFollowsSelection(bool open)
    {
        if (latest?.Inbox is not { } inbox) return false;
        // RevealSelected is the one caller that asks with open false: a terminal in front (TasksBoard.Reveal).
        var terminalInFront = !open;
        // A task just added from the panel (InboxGlow) is no explicit "show": its line is already brought into view.
        var justAdded = inboxJustAdded;
        inboxJustAdded = null;
        if (selectedId.HasNoValue) return true;
        var id = selectedId.Value;
        if (justAdded == id) open = false;
        var row = AllRows(latest).FirstOrDefault(r => r.Id == id);
        if (open && row is { Expanded: true })
        {
            // A SHOW FROM OUTSIDE REPLACES THE PAGE (the tester's L2): back goes to the list, so the stack is cleared. Only
            // a subtask opened from its parent's page stacks (OpenSubtaskPage). The one exception keeps "Open parent"
            // natural: showing the page right under this one on the stack goes back to it, popping it. The list's scroll
            // place stays the one taken when the first page opened.
            // The manager's page goes the same way (task 6c4c067f); its list place is the one to come back to.
            if (managerPage)
            {
                LeaveManagerPage();
                inboxPageStack.Clear();
            }
            else if (inboxPage is { } current && current != id)
            {
                if (inboxPageStack.TryPeek(out var under) && under == id) inboxPageStack.Pop();
                else inboxPageStack.Clear();
            }
            else if (inboxPage is null) inboxListOffset = Scroller.VerticalOffset;
            inboxPage = id;
            if (inbox.Tabbed && inbox.TabToShow(id, inboxTab) is { HasValue: true } tab)
            {
                var was = inboxTab;
                inboxTab = tab.Value;
                hostedOnly = false; // a follow to a line of his own ends the hosted filter (task 9f4dc9a5), or that line stays hidden
                TabMovedFrom(was);
            }
            RedrawInbox();
            return true;
        }
        // TERMINAL IN FRONT (the owner: "let's highlight those inbox issues when selecting claude session / terminal
        // windows, as it's done with the list"). The List lights the task's line (PaintSelection, already done by the
        // selection's change) and brings it into view as little as it takes (RevealSelected). In the Inbox the line is
        // often not drawn at all: it sits in another tab than the one on show (a session's task is in Claude while the user
        // reads Needs you), so lighting it alone showed nothing. So the tab that holds it comes on show first, chosen by
        // InboxView.TabToShow: the tab on show stays while it holds the line, All included (All holds every line), else the
        // line's own tab. The line's own tab rather than All, because it is the switch a click on the bar makes
        // (ShowTask), so the two ways of picking a task from outside land in the same place, and the tab says what state the
        // task is in. The redraw that switches paints the selection on the new lines (DrawInbox's PaintInboxSelection).
        // NOT WITH A PAGE OPEN, mirroring the List: there a terminal in front moves the selection frame and never folds or
        // replaces an open thread, and a page is the Inbox's open thread (the PM's ruling, see the header), so the page and
        // the tab under it stay. NOT FOR A TASK THE INBOX HAS NO LINE FOR (a filter or the search hides it): the List moves
        // nothing then either. Under a search the tabs do not apply and the one list is already on show.
        if (inboxPage is not null || managerPage) return true;
        if (terminalInFront && inbox.Tabbed && inbox.TabToShow(id, inboxTab) is { HasValue: true } holder && holder.Value != inboxTab)
        {
            var was = inboxTab;
            inboxTab = holder.Value;
            hostedOnly = false; // a follow to a line of his own ends the hosted filter (task 9f4dc9a5), or that line stays hidden
            TabMovedFrom(was);
            // Brought into view once its line is drawn: a redraw held by a press in flight (MustWait) draws it later.
            inboxRevealPending = id;
            RedrawInbox();
            ApplyInboxReveal();
            return true;
        }
        if (inboxLines.TryGetValue(id, out var line)) line.Line.BringIntoView();
        return true;
    }

    // The line a terminal in front switched tabs for, brought into view once it is drawn (DrawInbox calls this too).
    Guid? inboxRevealPending;

    // Dropped unshown once the selection has moved to another task: a later draw must not scroll to a line nobody asked for.
    void ApplyInboxReveal()
    {
        if (inboxRevealPending is not { } id) return;
        if (!Picked(id))
        {
            inboxRevealPending = null;
            return;
        }
        if (!inboxLines.TryGetValue(id, out var line)) return;
        inboxRevealPending = null;
        line.Line.BringIntoView();
    }

    // A SUBTASK ADDED FROM A PAGE'S THREAD (the tester's L1). The board does what it does for the List: the thread the box
    // was in folds and the new subtask opens on its own line (TasksBoard.AddSubtaskInThread). On a page that fold would
    // close the page, so once the add has worked the page and the tab are put back as they were, and the page's task is
    // opened again (TasksBoard.OpenPage). Outside a page, or on a refused add, nothing changes.
    bool WithInboxPageKept(Func<bool> add)
    {
        var (page, stack, tab, offset) = (inboxPage, inboxPageStack.Reverse().ToArray(), inboxTab, inboxListOffset);
        var added = add();
        if (!added || page is not { } id || latest?.Inbox is null) return added;
        inboxPage = id;
        inboxPageStack.Clear();
        stack.ToList().ForEach(inboxPageStack.Push);
        inboxTab = tab;
        inboxListOffset = offset;
        inboxGlowPending = null;
        if (Actions?.OpenPage is { } open) open(id);
        RedrawInbox();
        return added;
    }

    // --- drawing -------------------------------------------------------------------------------------------------------

    // Part of the redraw signature: the page's stack and the task's PR links (which no other signature reads).
    string InboxPageSignature(TasksView view) =>
        inboxPage is not { } id ? ""
        : $"|page{id}|{string.Join(',', inboxPageStack)}|" + string.Join(',', AllRows(view).Where(r => r.Id == id).SelectMany(r => r.PullRequests.Select(p => p.Key + (r.PullRequestStates.TryGetValue(p.Key, out var s) ? ":" + s : ""))))
            // Its issue chips (task 4c1efc97): a new issue, or one that closed, redraws.
            + "|" + string.Join(',', AllRows(view).Where(r => r.Id == id).SelectMany(r => r.Issues).Select(i => i.Link.Key + (i.Closed ? "!" : "")))
            // Its brief (final review F10, PageBrief): SetBrief stamps a new time on every new text, so the time is enough.
            + "|brief" + string.Join(',', AllRows(view).Where(r => r.Id == id).Select(r => r.Brief is { } b ? b.At.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture) : ""))
            // Its header's machine chip (Deskbar task c853011f, PageMachineChip): a session moving between machines redraws.
            + "|on" + string.Join(',', AllRows(view).Where(r => r.Id == id).Select(r => $"{r.Host}{r.HostMachine}{r.LocalMachine}"))
            + PermissionSignature(id) + McpSignature(id) + AnswersSignature(view, id)
            // Its Fixed by and Fixes bands (Deskbar task 29187cc1): a fixed task closing on another page changes this one.
            + "|" + string.Join(',', AllRows(view).Where(r => r.Id == id).Select(FixLinksSignature))
            // A start in flight (task ef2b68c9): the page's play button goes until its session is found (ClaudeAction).
            + (AllRows(view).Any(r => r.Id == id && r.Starting) ? "|starting" : "")
            // A finished task's chat starting or ending a turn (task 6664f5e3, InboxTabs.WithTurnUnderWay): the header's
            // words and the Close row follow it. Only a Done task's, so other pages do not redraw at every turn.
            + (AllRows(view).Any(r => r.Id == id && r.Status == TaskStatus.Done) && TurnUnderWay(id) ? "|turn" : "")
            // Which of his comments wait under the working line as the chat stands now (Deskbar task a34f181d,
            // TasksWindow.Transcript.cs UnreadKey): a turn that began or ended moves an unmarked one, and the page draws again.
            + "|unread" + string.Join(';', AllRows(view).Where(r => r.Id == id).Select(UnreadKey))
            // Where his read comments stand in the chat (Deskbar task d62800e6, TasksWindow.Transcript.cs PlacesKey): a wake
            // line the transcript shows only now moves one, and the page draws again.
            + "|at" + string.Join(';', AllRows(view).Where(r => r.Id == id).Select(PlacesKey))
            // Working by its subagents alone or by a turn (Deskbar task a4094a85): the header's words differ, the mark not.
            + (AllRows(view).Any(r => r.Id == id && r.ThroughAgents) ? "|agents" : "")
            // What an idle session waits on (Deskbar task a4094a85): a command or a Monitor starting or ending changes the words.
            + "|bg" + string.Join(',', AllRows(view).Where(r => r.Id == id).Select(r => r.WaitsInBackground ?? ""))
            + TerminalSignature;

    // The page over the list while one is open, or the list; a page whose task no longer has its thread open (closed,
    // deleted, folded by a filter or from elsewhere) is left, back to the list.
    void DrawInboxPage(TasksView view)
    {
        var row = inboxPage is { } id ? AllRows(view).FirstOrDefault(r => r.Id == id) : null;
        if (inboxPage is not null && row is not { Expanded: true })
        {
            inboxPage = null;
            inboxPageStack.Clear();
            Dispatcher.BeginInvoke(new Action(RestoreListOffset), System.Windows.Threading.DispatcherPriority.Loaded);
        }
        if (inboxPage is null || row is null)
        {
            InboxPage.Child = null;
            InboxPage.Visibility = Visibility.Collapsed;
            Scroller.Visibility = Visibility.Visible;
            pageScroller = null;
            pageScrolledFor = null;
            StopTranscript();
            ForgetPageComments();
            return;
        }
        var hold = HeldPlace(row.Id);
        var line = view.Inbox!.Lines.FirstOrDefault(l => l.Id == row.Id);
        // A finished task whose chat shows a turn under way reads as Claude working, with no Close row (task 6664f5e3,
        // InboxTabs.WithTurnUnderWay). What was drawn is kept, so ApplyTranscript redraws when the turn starts or ends.
        var turn = TurnUnderWay(row.Id);
        var lineMark = line?.Mark ?? MarkOfRow(row);
        // A mark that can hide a session at work (task 01ef5f52, InboxTabs.HidesWork) draws a Working chip while the chat's
        // turn runs, so its page is redrawn when the turn starts or ends, as a finished task's is.
        pageTurnDrawn = row.Status == TaskStatus.Done || InboxTabs.HidesWork(lineMark) ? turn : null;
        var mark = InboxTabs.WithTurnUnderWay(lineMark, turn);
        // CLAUDE AT WORK BEHIND A MARK THAT OUTRANKS WORKING (task 01ef5f52): "Waits for your merge" stays, and a Working chip
        // and a badge on the tile say the session is busy too. A session at work by the session list counts (a live one, or
        // one Deskbar is taking his message to, as MarkOfRow asks), and so does a turn in the chat the page follows.
        var worksBehind = InboxTabs.WorksBehindMark(mark, row.LiveCount > 0 && row.WorkingCount > 0 || row.TakingMessage, turn);
        Scroller.Visibility = Visibility.Collapsed;
        EmptyText.Visibility = Visibility.Collapsed;
        InboxHeader.Visibility = Visibility.Collapsed;
        InboxFooter.Visibility = Visibility.Collapsed;
        InboxPage.Visibility = Visibility.Visible;
        // The thread's comment box is drawn by Thread below, and authors[id] with it, which is what Esc's fold reads.
        var dock = new DockPanel { LastChildFill = true };
        var top = PageTop(row, mark, worksBehind);
        DockPanel.SetDock(top, Dock.Top);
        dock.Children.Add(top);
        // While a subtask is open the row has no "Close task" (task d73038e1, FinishedRow), only "Not done yet…".
        if (mark is InboxMark.Finished or InboxMark.FinishedNotRunning or InboxMark.DeployUnchecked && !row.Closing)
        {
            var bottom = FinishedRow(row);
            DockPanel.SetDock(bottom, Dock.Bottom);
            dock.Children.Add(bottom);
        }
        // A SHORT CHAT SITS AT THE BOTTOM, READ FROM THE BOTTOM UP, like a messenger (the PM's fix 1 after checkpoint 1, and
        // again since task 6da6758f). Task 5ee182cf had turned it around for one release: Petre's "chat shouldn't collapse on
        // me" was a guess at this layout (option A, "a, likely"), so the body went to the top with the empty room under it.
        // On the build that did it, his very next task was "show text closer to the bottom, not the top", a screenshot of a
        // short chat at the top of an empty page. What that complaint really meant was the settled and earlier comments
        // folding away, and those still stay (ThreadComments). So the body is bottom-aligned again: the newest message sits
        // just above the comment box, which is docked below the scroller (TasksWindow.DockedBox.cs), and the empty room is
        // between the header and the chat. The scroller arranges its content at least as tall as the view, so the body's own
        // alignment does it. Once the chat is taller than the page it scrolls and follows its newest (KeepPlace: a page that
        // cannot scroll counts as at its end, so it is held at its end as it grows past the view).
        FollowTranscript(row.Id);
        // Chat | Terminal under the header, for a page that follows a session (TasksWindow.Terminal.cs, task e89c5fa8).
        if (PageTabs(row.Id) is { } tabs)
        {
            DockPanel.SetDock(tabs, Dock.Top);
            dock.Children.Add(tabs);
        }
        // The chat's comments that did not change since the last draw are handed back as they were (TasksWindow.PageReuse.cs),
        // so a redraw does not rebuild the question's card under the pointer.
        FrameworkElement page;
        BeginPageComments();
        try
        {
            page = PageBody(row, mark);
        }
        finally
        {
            EndPageComments();
        }
        page.VerticalAlignment = VerticalAlignment.Bottom;
        var body = PageContent(row.Id, page);
        // A FastScrollViewer like every other scroller in the panel (FastScrollViewer.cs, task 85df5e3f), so a page's chat
        // scrolls as far per wheel notch as the list it was opened from.
        pageScroller = new FastScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Content = body,
        };
        // The scroller goes in with its scroll-to-end button laid over it (TasksWindow.ScrollToEnd.cs, task 6230c46b).
        dock.Children.Add(WithScrollToEnd(pageScroller));
        DockBottom(dock, row, pageScroller);
        InboxPage.Child = dock;
        SettlePageScroll(pageScroller, row.Id, hold);
    }

    // The place to come back to on a redraw of the page of `id`: the one held from before (a redraw that came while the
    // content was short must not forget it), else where the old scroller is now. A page just opened has none and goes to
    // its end. Shared by a task's page and the manager's (task 6c4c067f, keyed by ManagerSession.PageId).
    PagePlace? HeldPlace(Guid id) =>
        pageScrolledFor != id ? null
        : pageHold is { } held && held.Task == id ? held
        : pageScroller is { } was ? new PagePlace(id, AtPageEnd(was.VerticalOffset, was.ScrollableHeight), was.VerticalOffset)
        : null;

    // The new page's scroller, just put in InboxPage, settles: opened, at its end, where the newest messages and the box
    // are; redrawn, where it was held (KeepPlace keeps it there while content arrives or goes).
    void SettlePageScroll(ScrollViewer scroller, Guid id, PagePlace? hold)
    {
        // A page it did not settle last has just opened: its box takes the keyboard after the draw (TasksWindow.PageFocus.cs).
        if (pageScrolledFor != id) pageJustOpened = true;
        pageScrolledFor = id;
        pageHold = hold;
        scroller.ScrollChanged += (_, e) => KeepPlace(scroller, e);
        // His own input ends the hold, so it can never fight his scrolling (a wheel, a click or drag on the bar, a key, a touch).
        void Release() { if (ReferenceEquals(scroller, pageScroller)) pageHold = null; }
        scroller.PreviewMouseWheel += (_, _) => Release();
        scroller.PreviewMouseDown += (_, _) => Release();
        scroller.PreviewKeyDown += (_, _) => Release();
        scroller.PreviewTouchDown += (_, _) => Release();
        InboxPage.UpdateLayout();
        if (hold is null) scroller.ScrollToEnd();
        else scroller.ScrollToVerticalOffset(hold.AtEnd ? scroller.ScrollableHeight : hold.Offset);
        InboxPage.UpdateLayout();
    }

    // THE PAGE KEEPS ITS PLACE WHILE ITS CONTENT ARRIVES OR GOES (the owner: "the chat scrolls up by itself"). The chat of a
    // task with a session is a stream that the transcript poll fills in. When the poll's source goes missing for a moment
    // the stream empties, the scroller pulls its offset up to what still fits, and the content comes back only at a later
    // poll or redraw, which would then read the pulled-up offset as the owner's. So the place is held in `pageHold`:
    //   * it is made when a redraw finds none (from the old scroller), or here, when a change of the content pulls the
    //     offset up on its own (the offset BEFORE the pull, and whether it was at the end);
    //   * every later layout that gives the content more room puts the offset back toward it, up to what exists;
    //   * it is cleared only by his own input on the scroller (DrawInboxPage) or by leaving the page. Reaching the place
    //     does not clear it: a redraw can make the content short again.
    // A page held at its end stays at its end as the chat grows; one held at an offset is moved only toward that offset, never past it.
    void KeepPlace(ScrollViewer scroller, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, scroller) || !ReferenceEquals(scroller, pageScroller) || pageScrolledFor is not { } task) return;
        if (pageHold is not { } hold)
        {
            if (e.VerticalChange >= 0 || (e.ExtentHeightChange >= 0 && e.ViewportHeightChange <= 0)) return;
            var before = e.VerticalOffset - e.VerticalChange;
            var wasAtEnd = AtPageEnd(before, e.ExtentHeight - e.ExtentHeightChange - (e.ViewportHeight - e.ViewportHeightChange));
            pageHold = new PagePlace(task, wasAtEnd, before);
            return;
        }
        var wanted = hold.AtEnd ? scroller.ScrollableHeight : Math.Min(hold.Offset, scroller.ScrollableHeight);
        if (scroller.VerticalOffset < wanted - 0.5) scroller.ScrollToVerticalOffset(wanted);
    }

    // The mark a task's page shows when the task has no Inbox line of its own (a subtask opened from its parent's page).
    static InboxMark MarkOfRow(TaskRowView row) =>
        row.Status == TaskStatus.Closed ? InboxMark.Closed
        : row.SnoozedUntil is not null ? InboxMark.Snoozed
        // Deskbar-reports #137: the hourglass, as the task's own Inbox line wears it (InboxTabs.MarkOf).
        : row.Status == TaskStatus.WaitingOnOthers ? InboxMark.WaitsOnOthers
        : DeployWait.Waits(row.Status, row.Delivery.Shipping && !row.Delivery.Unchecked, row.QuestionOptions.Count, row.AwaitsDeploy) ? InboxMark.WaitsForDeploy
        // Only a merge asked (task b99e5596, AskedPullRequests.AsksMerge): the merge glyph, as the task's Inbox line has.
        : row.AsksMerge ? InboxMark.ReadyToMerge
        : row.Status == TaskStatus.WaitingOnYou ? InboxMark.Asks
        // A Done task with a session at work right now shows Claude working (task 9b7ac449, InboxTabs.DoneAtWork).
        // WorkingCount comes from the session list, so it is 0 without one and the task stays finished. No live session is
        // asked for (task 573d3323, InboxTabs.DoneAtWork): WorkingCount counts live sessions only, and TakingMessage a
        // session Deskbar is taking his message to, which is not live yet while its cold conversation is compacted.
        : row.Status == TaskStatus.Done && (row.WorkingCount > 0 || row.TakingMessage) ? InboxMark.Working
        // Its session cannot check the deploy (task 485ba96b): the dashed ring, as the task's Inbox line has.
        : row.Status == TaskStatus.Done ? row.Delivery.Shipping ? row.Delivery.Unchecked ? InboxMark.DeployUnchecked : InboxMark.FinishedNotRunning : InboxMark.Finished
        // Claude's with no session yet is not a note (task 72358c2f, InboxTabs.NotStarted): a note is one of Petre's own.
        : !row.Claudes && row.Assignee.IsClaude ? InboxMark.NotStarted
        : !row.Claudes ? InboxMark.Note
        : row.LiveCount > 0 && row.WorkingCount > 0 ? InboxMark.Working
        // An open pull request and nothing asked: waits for someone else's merge, as InboxTabs.MarkOf has it.
        : row.WaitsForMerge ? InboxMark.WaitsForMerge
        // Merged, not running yet (task 4eb1c69b), as InboxTabs.MarkOf has it: a task not Done ships only when merged.
        : row.Delivery.Shipping ? InboxMark.MergedNotRunning
        : InboxMark.Idle;

    /// <summary>The automation name of the page header's chip naming this PC (Deskbar task c853011f), for the tests.</summary>
    internal const string LocalMachineChipName = "Runs on this PC";

    // The page header's machine chip for THIS PC (see "WHERE IT RUNS" in the header): this PC's name in an outlined pill,
    // else none. A session on a paired server draws nothing here: the bright server chip right after the state words
    // (Deskbar task f5789254, PageServerChipTag) already names that machine, and returning a second HostChip here drew the
    // server twice side by side (Deskbar task d0db52bd, "two chips").
    // A click opens the machine menu (Deskbar task d2788f42, OpenMachineMenu) to move the session to a server. It has no
    // click when the app cannot move sessions (no RestartOn) or the line is in its undo window, as before.
    UIElement? PageMachineChip(TaskRowView row)
    {
        if (row.Host.HasValue && row.HostMachine is not null) return null;
        if (row.LocalMachine is not { } here) return null;
        var margin = new Thickness(0, 0, 8, 4);
        var name = Text(here, 11, InboxLook.Ink2);
        if (row.Closing || Actions?.RestartOn is null)
        {
            var still = new Border
            {
                Child = name, Padding = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1), BorderBrush = InboxLook.StrongLine, Margin = margin,
                VerticalAlignment = VerticalAlignment.Center, ToolTip = $"Runs on {here}, this PC",
            };
            AutomationProperties.SetName(still, LocalMachineChipName);
            return still;
        }
        Button? chip = null;
        chip = InboxButton(name, LocalMachineChipName, () => OpenMachineMenu(row.Id, Maybe<Guid>.None, here, chip),
            new Thickness(6, 0, 6, 0), Brushes.Transparent, 9, InboxLook.StrongLine, ClickIgnored);
        chip.Margin = margin;
        chip.VerticalAlignment = VerticalAlignment.Center;
        chip.ToolTip = $"Runs on {here}, this PC. Click to move it to a server.";
        return chip;
    }

    // The page header's chip for a paired server (Deskbar task d2788f42): the line's bright HostChip, except that a click
    // opens the machine menu rather than filtering at once. Quiet (an undo window) or with nothing to do, HostChip's own.
    FrameworkElement PageServerChip(TaskRowView row, Guid host, string machine)
    {
        var margin = new Thickness(0, 0, 10, 4);
        if (row.Closing || (Actions?.RestartOn is null && Actions?.ShowOnServer is null))
            return HostChip(host, machine, row.Closing, margin, fontSize: 12);
        Button? chip = null;
        chip = InboxButton(Text(machine, 12, InboxLook.ServerCyan), HostChipName,
            () => OpenMachineMenu(row.Id, Maybe.From(host), machine, chip), new Thickness(6, 0, 6, 0),
            InboxLook.ServerFill, 9, InboxLook.ServerCyan, ClickIgnored);
        chip.Margin = margin;
        chip.VerticalAlignment = VerticalAlignment.Center;
        chip.ToolTip = $"Runs on {machine}. Click to move it to another machine, or to list the tasks running there.";
        return chip;
    }

    /// <summary>The machine menu's words (Deskbar task d2788f42), for the tests.</summary>
    internal static string MoveToMachineText(MoveTarget target) => target.Here ? "Move to this PC" : $"Move to {target.Label}";

    internal static string ListOnServerText(string machine) => $"List tasks on {machine}";

    internal const string NowhereToMoveText = "No other machine can take it now";

    /// <summary>
    /// THE MACHINE MENU (Deskbar task d2788f42, "clicking the chip inside the task should offer me to take it to another
    /// server, or local"), under the page header's machine chip: one "Move to" per machine the task's latest session can
    /// move to now (RestartTargets, the same list as the "⋯" menu's "Restart on", so the same move, SessionMover.Restart),
    /// greyed words when there is none, then, on a server's chip, the line chip's filter ("List tasks on"), which the click
    /// used to do alone. Each item runs once the menu has closed. Internal, and answering the menu, for the tests.
    /// </summary>
    internal ContextMenu OpenMachineMenu(Guid id, Maybe<Guid> host, string machine, UIElement? anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        void Later(Action act) => Dispatcher.BeginInvoke(act, System.Windows.Threading.DispatcherPriority.Input);
        var targets = Actions?.RestartOn is null ? [] : Actions.RestartTargets?.Invoke(id) ?? [];
        targets.ToList().ForEach(target => menu.Items.Add(
            Item(MoveToMachineText(target), () => Later(() => Actions?.RestartOn?.Invoke(id, target.Word))).WithIcon(TaskMenuIcons.RestartOn)));
        if (targets.Count == 0)
        {
            var none = Item(NowhereToMoveText).WithIcon(TaskMenuIcons.RestartOn);
            none.IsEnabled = false;
            menu.Items.Add(none);
        }
        if (host.HasValue && Actions?.ShowOnServer is { } show)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Item(ListOnServerText(machine), () => Later(() => show(host.Value))).WithIcon(TaskMenuIcons.ShowInPanel));
        }
        OpenMenu(menu);
        return menu;
    }

    // The state in words, the page's second row (spec, "The page").
    static string PageStateWords(TaskRowView row, InboxMark mark) => mark switch
    {
        InboxMark.Asks => "Waits for your answer",
        InboxMark.ReadyToMerge => "Waits for your merge",
        InboxMark.WentQuiet => row.Status == TaskStatus.WaitingOnYou ? "Could not be restarted" : "Went quiet: no update for a while",
        // A finished parent with open subtasks cannot be closed yet (task d73038e1, TaskViews.FinishedWaitsForSubtasks), so
        // the page does not ask for the close: it says what the close waits for.
        InboxMark.Finished => row.CloseHeldBy > 0 ? TaskViews.FinishedWaitsForSubtasks(row.CloseHeldBy) : "Finished. Check it and close",
        InboxMark.FinishedNotRunning => "Finished. Not running yet",
        InboxMark.DeployUnchecked => "Finished. " + RunningChanges.UncheckedWords,
        // Working by its subagents alone, its own turn over (Deskbar task a4094a85, ClaudeActivity.ThroughAgents).
        InboxMark.Working => row.ThroughAgents ? "Claude's agents are working" : "Claude is working",
        // A comment of his the session took but started no turn with (task 9174d637, CommentWaker.NotPickedUp) says so and
        // what Deskbar does about it, rather than a bare "Claude is idle" over an answered question.
        // A session waiting for the runs on its merge, which Deskbar follows and will wake it for (task 6467ebcd,
        // RepoWatch.RunWaitOf), is waiting, not idle: the words name the run. An unpicked comment of his comes first, as
        // that is the thing to fix.
        // A session whose turn ended with a background command or a Monitor of its own running (Deskbar task a4094a85,
        // BackgroundWork.WaitWords) is idle, it spends nothing, but it waits: the words name what for.
        InboxMark.Idle => row.NotPickedUp ?? row.WaitsForRuns?.Words ?? row.WaitsInBackground ?? (row.LiveCount > 0 ? "Claude is idle" : "No live session"),
        InboxMark.WaitsForMerge => "Waits for merge",
        // Merged, not running yet (task 4eb1c69b): the run it waits for when Deskbar follows one, as Idle's words did.
        InboxMark.MergedNotRunning => row.NotPickedUp ?? row.WaitsForRuns?.Words ?? "Merged. Not running yet",
        InboxMark.UsageLimit => "Waits for the usage limit",
        InboxMark.MachineBusy => "Waits for the machine to calm down",
        // Queued under the cap (task 0a64f87a): it goes by itself, so the words say so rather than ask anything.
        InboxMark.WaitsForSlot => "Waits for a free slot, starts by itself",
        // Held by hand (task 5e98db4d): nothing lifts it but him, so the words name the two things that do.
        InboxMark.HeldByYou => "Held by you. Start anyway or a comment carries on",
        InboxMark.Closed => "Closed",
        InboxMark.Snoozed => "Snoozed",
        // Deskbar-reports #137: what ends the wait, since nothing is the user's to do.
        InboxMark.WaitsOnOthers => "Waiting on others. Their comment brings it back",
        InboxMark.AsksPermission => "Waits for your yes or no",
        InboxMark.WaitsForDeploy => DeployWait.Words(row.DeployBuilt is { } built ? Maybe.From(built) : Maybe<bool>.None),
        // Claude's, and no session has taken it up (task 72358c2f): nothing starts it by itself, so the words say how.
        InboxMark.NotStarted => "Claude's. Not started yet",
        _ => "A note. No Claude on it yet",
    };

    // THE DEPLOY TRACK (task 1565789d, DeployWait, the mockup's option A): Merged › Built › Deploy: yours › Running, a
    // pill per step. Merged is ticked (the mark only shows for a merged change); Built is ticked once every deploy pull
    // request has ended, plain while one is open, and left out for a task with none, since nothing says a build happened;
    // the deploy is amber because it is his step; Running stays plain, as nothing has shown the change running yet.
    // Named "State" for a screen reader, as the words it replaces are.
    FrameworkElement DeployTrack(TaskRowView row)
    {
        var track = new WrapPanel { Margin = new Thickness(0, 0, 10, 4), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(track, "State: " + PageStateWords(row, InboxMark.WaitsForDeploy));
        Border Step(string text, Brush ink, Brush edge) => new()
        {
            BorderBrush = edge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 1, 7, 1),
            Child = Text(text, 12, ink, FontWeights.SemiBold, new Thickness(0)),
        };
        var steps = new List<FrameworkElement> { Step("✓ Merged", InboxLook.DoneInk, InboxLook.StrongLine) };
        if (row.DeployBuilt is { } built)
            steps.Add(built ? Step("✓ Built", InboxLook.DoneInk, InboxLook.StrongLine) : Step("Built", InboxLook.Ink3, InboxLook.Hairline));
        steps.Add(Step("Deploy: yours", InboxLook.Amber, InboxLook.Amber));
        steps.Add(Step("Running", InboxLook.Ink3, InboxLook.Hairline));
        return Track(track, steps);
    }

    // THE TRACK OF A DEPLOY NOBODY CAN CHECK (task 485ba96b, DeliveryStage.Unchecked; the mockup,
    // https://claude.ai/artifact/GYJRsxJuNsTiZWJsA3XMA1): Merged › Built › Deploy: can't check, the last step a dashed pill
    // in grey, the broken outline the mark's dashed ring has. No Running step: nobody can say whether it runs, and that
    // is what the dashed step already says. Built as the deploy track builds it, from the task's deploy pull requests.
    FrameworkElement UncheckedTrack(TaskRowView row)
    {
        var track = new WrapPanel { Margin = new Thickness(0, 0, 10, 4), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(track, "State: " + PageStateWords(row, InboxMark.DeployUnchecked));
        Border Step(string text) => new()
        {
            BorderBrush = InboxLook.StrongLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 1, 7, 1),
            Child = Text(text, 12, InboxLook.DoneInk, FontWeights.SemiBold, new Thickness(0)),
        };
        var steps = new List<FrameworkElement> { Step("✓ Merged") };
        if (row.DeployBuilt == true) steps.Add(Step("✓ Built"));
        steps.Add(TaskStatusMarks.DashedPill("Deploy: can't check", 12, InboxLook.Ink2, InboxLook.Ink3, FontWeights.SemiBold));
        return Track(track, steps);
    }

    // A track's steps with an arrow between each two.
    static FrameworkElement Track(WrapPanel track, IReadOnlyList<FrameworkElement> steps)
    {
        TextBlock Arrow() => Text("›", 12, InboxLook.Ink3, FontWeights.Normal, new Thickness(5, 0, 5, 0));
        steps.Select((step, i) => (step, i)).ToList().ForEach(x =>
        {
            if (x.i > 0) track.Children.Add(Arrow());
            track.Children.Add(x.step);
        });
        return track;
    }

    // The page's title block: bold when important, italic when urgent, struck through while closing or closed, folded to two lines
    // unless its task is in unfoldedTitles (task e487e2e6, see PageTop).
    PageTitleBlock TitleBlock(TaskRowView row)
    {
        const double size = 16;
        var text = new TextBlock
        {
            Tag = TitleTag,
            Text = row.Title.ReplaceLineEndings(" "),
            FontSize = size,
            LineHeight = FontFamily.LineSpacing * size,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = row.Important ? FontWeights.Bold : FontWeights.SemiBold,
            FontStyle = row.Urgent ? FontStyles.Italic : FontStyles.Normal,
            Foreground = InboxLook.Ink,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            // A closed task's title is struck through, not only one in its undo window (task 36e8f75c).
            TextDecorations = row.Closing || row.Status == TaskStatus.Closed ? TextDecorations.Strikethrough : null,
        };
        var title = new PageTitleBlock(text)
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 3, 4, 0),
            Folded = !unfoldedTitles.Contains(row.Id),
            FoldChanged = foldedNow =>
            {
                if (foldedNow) unfoldedTitles.Remove(row.Id);
                else unfoldedTitles.Add(row.Id);
            },
        };
        return title;
    }

    // The tasks whose page title is shown whole (task e487e2e6). In memory, never saved.
    readonly HashSet<Guid> unfoldedTitles = [];

    internal const string WorkingChipTag = "page-working-chip";
    // The page header's server chip (Deskbar task f5789254), told apart from the session lines' chips for the tests.
    internal const string PageServerChipTag = "page-server-chip";
    internal const string WorkingBadgeTag = "page-working-badge";
    // The Working chip at the end of a working session's line (Deskbar task a9a9cdf7), told apart from the header's for the tests.
    internal const string SessionWorkingChipTag = "session-working-chip";

    // THE WORKING CHIP (task 01ef5f52): a blue-rimmed pill with the turning working arc and "Working", drawn as the deploy
    // track's steps are (DeployTrack), so it reads as a state beside the state words rather than as a link. Named for a screen
    // reader and explained on hover: the mark stays his step, and the session is busy meanwhile.
    // `sessionLine` draws the same chip at the end of a working session's line in the thread (Deskbar task a9a9cdf7, see
    // SessionLine): its own tag, no bottom margin and centred on the line, so it sits level with the session's words.
    static FrameworkElement WorkingChip(bool sessionLine = false)
    {
        var chip = new Border
        {
            Tag = sessionLine ? SessionWorkingChipTag : WorkingChipTag,
            BorderBrush = InboxLook.Blue,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(6, 1, 7, 1),
            Margin = sessionLine ? new Thickness(6, 0, 0, 0) : new Thickness(0, 0, 10, 4),
            VerticalAlignment = sessionLine ? VerticalAlignment.Center : VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left,
            ToolTip = "Claude is working on it now",
            Child = Row(
                WithMargin(InboxMarks.Icon("working", 11, InboxLook.Blue, turning: true), new Thickness(0, 0, 5, 0)),
                Text("Working", 12, InboxLook.Blue, FontWeights.SemiBold, new Thickness(0))),
        };
        AutomationProperties.SetName(chip, "Claude is working");
        return chip;
    }

    static FrameworkElement WithMargin(FrameworkElement part, Thickness margin)
    {
        part.Margin = margin;
        part.VerticalAlignment = VerticalAlignment.Center;
        return part;
    }

    // THE BADGE ON THE TILE (task 01ef5f52, "maybe on top of the pr sign"): a small disc with the turning arc over the tile's
    // bottom-right corner, so the glyph keeps saying what is his to do and the badge says Claude is busy. The tile goes into a
    // grid with the badge over it; the grid takes the tile's margin so the header's layout does not move.
    static UIElement WithWorkingBadge(Border tile)
    {
        var badge = new Border
        {
            Tag = WorkingBadgeTag,
            Width = 14,
            Height = 14,
            CornerRadius = new CornerRadius(7),
            Background = InboxLook.Background,
            BorderBrush = InboxLook.Raised,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -4, -4),
            IsHitTestVisible = false,
            Child = Centred(InboxMarks.Icon("working", 10, InboxLook.Blue, turning: true)),
        };
        var grid = new Grid { Margin = tile.Margin, VerticalAlignment = tile.VerticalAlignment };
        tile.Margin = new Thickness(0);
        grid.Children.Add(tile);
        grid.Children.Add(badge);
        return grid;
    }

    // worksBehind: Claude is at work while the mark shows something else (task 01ef5f52, InboxTabs.WorksBehindMark), so the
    // tile wears a turning badge and the state row a Working chip.
    UIElement PageTop(TaskRowView row, InboxMark mark, bool worksBehind)
    {
        // THE TOP ROW IS A PageHeadFlow (task 5046fbdb): the back arrow and the tile on the left, the strip on the right, and
        // a long title flowing around the strip, its first line beside the buttons and the rest at full width under them.
        // The parts are made here and handed to it at the end; its remarks say how it lays them out.
        var lead = new List<UIElement>();
        var back = GlyphButton("back", InboxPageBackText, BackFromPage, "Back (Esc)");
        if (!pageInWindow) lead.Add(back);
        var tile = new Border
        {
            Tag = InboxMarkTag, Width = 28, Height = 28, CornerRadius = new CornerRadius(9), Background = InboxLook.Raised,
            Margin = new Thickness(4, 1, 10, 0), VerticalAlignment = VerticalAlignment.Top, ToolTip = LineWords(row, mark),
            Child = Centred(InboxMarks.Icon(InboxMarks.IconOf(mark), 16, InboxMarks.InkOf(mark), InboxLook.Raised, turning: mark == InboxMark.Working)),
        };
        // The tile asks the session to recheck the state on a click (task c980f8c0, RecheckButton), as a line's does.
        // The icon leaves the tile first: an element has one parent, and the button is about to take it as its content.
        var tileIcon = tile.Child;
        tile.Child = null;
        // Its words are the line's (task 6467ebcd): a session waiting on its merge's runs is not called "Idle" here either.
        if (RecheckButton(row, tileIcon, LineWords(row, mark)) is not { } recheckTile) tile.Child = tileIcon;
        else
        {
            recheckTile.Width = 28;
            recheckTile.Height = 28;
            recheckTile.HorizontalAlignment = HorizontalAlignment.Stretch;
            tile.Child = recheckTile;
        }
        lead.Add(worksBehind ? WithWorkingBadge(tile) : tile);
        // "⋯" ends the strip of the menu's everyday actions (task 36df8809, PageButtons); PageHeadFlow keeps the title's
        // first line its floor beside it.
        pageButtons = null;
        FitStrip? strip = null;
        // The panel's × at the strip's right end, on a page in the docked panel only (task 180e68c0, ClosePanelButton).
        var closePanel = pageInWindow ? null : ClosePanelButton();
        // A task in its undo window has no "⋯" and no actions, but the panel still closes: the × alone.
        if (row.Closing && closePanel is not null)
        {
            strip = new FitStrip(PageButtonSlot) { FromRight = true, VerticalAlignment = VerticalAlignment.Top };
            strip.Children.Add(closePanel);
        }
        if (!row.Closing)
        {
            var more = GlyphButton("more", "More", () => OpenMenuFor(row.Id), "Edit, status, move, delete");
            more.VerticalAlignment = VerticalAlignment.Top;
            menuButtons[row.Id] = more;
            // A finished task's page ends with its own Close task (DrawInboxPage, FinishedRow), so the strip has none.
            var finishedRow = mark is InboxMark.Finished or InboxMark.FinishedNotRunning or InboxMark.DeployUnchecked;
            // A FINISHED TASK CLAUDE IS AT WORK ON OFFERS NO CLOSE AT ALL (task 6664f5e3, Petre: "working shouldn't be
            // closed"). Its Close row goes while the turn runs (DrawInboxPage), and the strip's tick would only move the
            // same click up to the header; so the strip leaves it out too, and both come back when the turn ends. The
            // "⋯" menu still has Close for a deliberate one.
            var doneAtWork = row.Status == TaskStatus.Done && mark == InboxMark.Working;
            strip = PageButtons(row, more, finishedRow || doneAtWork, closePanel);
        }
        // THE TITLE SHOWS TWO LINES AT MOST (task e487e2e6; the owner: "this top bar is taking too much space sometimes").
        // People dictate a whole request as a title, and nine lines of it pushed the chat down. A long title is folded to two
        // lines ending in "…", and a click on it shows all of it, a second click folds it again (PageTitleBlock, which says why
        // the cut is a line height and a measure). The click has no other meaning on the page's title, so nothing was taken
        // from it. Which titles are open is kept here by task id, in memory only, because Draw builds the block again and
        // would fold it on every redraw. A title that fits in two lines has no click, hand or tooltip: it is as it was.
        // LineHeight is the font's own natural one (at 16 DIP, as the block had before), so a title that fits is no taller.
        // A long title's later lines start where the state row under it does (PageStateLeft), under the tile.
        var first = new PageHeadFlow(lead, strip, renaming == row.Id ? TextOf(row).Title : TitleBlock(row))
        {
            TitleFloor = PageTitleFloor,
            TextLeft = PageStateLeft,
        };

        var second = new WrapPanel { Margin = new Thickness(PageStateLeft, 6, 0, 0) };
        // The Priority checkbox first (Deskbar task 861bbb5a, PriorityToggle), in the panel and in a window alike.
        if (PriorityToggle(row) is { } priority) second.Children.Add(priority);
        // The Evergreen checkbox right after it (Deskbar task 8e5b3ab2, EvergreenToggle).
        if (EvergreenToggle(row) is { } evergreen) second.Children.Add(evergreen);
        var words = Text(PageStateWords(row, mark), 12, mark is InboxMark.Asks or InboxMark.ReadyToMerge or InboxMark.WentQuiet or InboxMark.AsksPermission ? InboxLook.Amber : InboxLook.Ink2,
            FontWeights.SemiBold, new Thickness(0, 0, 10, 4));
        AutomationProperties.SetName(words, "State");
        // A CLOSED DUPLICATE NAMES ITS ORIGINAL (Deskbar task 3c6918f0, Petre on a duplicate's page that said only "Closed":
        // "those duplicates aren't mentioned or showing on the issues, should be"). The "Duplicate of" line sat at the very
        // top of the chat (TasksWindow.Links.cs), and a page opens scrolled to the bottom, so on a long chat it was never
        // seen. Now the header says "Duplicate of" and the original's title follows as a link (added after the state
        // below), which shows that task as the chat's link line does (ShowTask). Only while closed: a reopen drops the link
        // (TaskBoard.Unduplicated), and the chat's "Closed as a duplicate of" line keeps the history (TaskService.MarkDuplicate).
        // Read from the row's DuplicateOfId and DuplicateOfTitle, which every row has: Links is filled only for an expanded
        // row, and a task window's row (TasksBoard.DetailOf) is not one, so its header would have kept saying "Closed".
        var duplicateOf = mark == InboxMark.Closed && row is { DuplicateOfId: { } originalId, DuplicateOfTitle: { } originalTitle }
            ? new TaskLinkView(originalId, originalTitle, "", false, TaskLinkKind.DuplicateOf)
            : null;
        if (duplicateOf is not null) words.Text = $"{TaskViews.DuplicateName} of";
        // Waiting for his deploy (task 1565789d, option A): the steps instead of the words, done ones ticked, his in amber.
        // A deploy its session cannot check (task 485ba96b): the steps too, the last one dashed.
        var state = mark == InboxMark.WaitsForDeploy ? DeployTrack(row)
            : mark == InboxMark.DeployUnchecked ? UncheckedTrack(row)
            : words;
        // The state words (or the track) ask the session to recheck them on a click too (task c980f8c0, RecheckButton). The
        // button takes the state's margin less its padding, and drops FlatButton's 1 DIP border, so the words stay where they were.
        if (RecheckButton(row, state, PageStateWords(row, mark)) is { } recheckState)
        {
            recheckState.BorderThickness = new Thickness(0);
            recheckState.Padding = new Thickness(4, 0, 4, 0);
            recheckState.Margin = new Thickness(state.Margin.Left - 4, state.Margin.Top, state.Margin.Right - 4, state.Margin.Bottom);
            recheckState.VerticalAlignment = VerticalAlignment.Top;
            state.Margin = new Thickness(0);
            second.Children.Add(recheckState);
        }
        else second.Children.Add(state);
        // Claude at work behind the mark (task 01ef5f52): the chip right after the state words, so "Waits for your merge ·
        // Working" reads as one sentence about the task.
        if (worksBehind) second.Children.Add(WorkingChip());
        // THE SERVER IT RUNS ON, AT THE TOP OF THE CHAT (Deskbar task f5789254; Petre, on the bright server chip of the
        // task's line: "put this at the top of the chat as well, bright, everywhere"). A task whose live session runs on a
        // paired server names that machine in the docked header, right after the state words, in the same cyan chip as
        // its lines (HostChip), so the page says where Claude works without opening the session list. A task whose sessions
        // all run on this PC has no chip, as on its line.
        // A CLICK OFFERS TO MOVE IT (Deskbar task d2788f42, "clicking the chip inside the task should offer me to take it to
        // another server, or local"): unlike a line's chip, which only filters, the page's chip opens the machine menu
        // (OpenMachineMenu): Move to each other server, Move to this PC, then the line chip's "List tasks on" filter.
        if (row.Host.HasValue && row.HostMachine is { } hostMachine)
        {
            var server = PageServerChip(row, row.Host.Value, hostMachine);
            server.VerticalAlignment = VerticalAlignment.Top;
            server.Tag = PageServerChipTag;
            second.Children.Add(server);
        }
        // The original a closed duplicate names (see duplicateOf above): its title in link blue, cut to one line, the whole
        // title on hover. It sits right after "Duplicate of", the words' own right margin less the button's padding.
        if (duplicateOf is not null)
        {
            var title = Text(duplicateOf.Title, 12, InboxLook.Blue, FontWeights.SemiBold);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            title.MaxWidth = 420;
            var original = InboxButton(title, $"{TaskViews.DuplicateName} of {duplicateOf.Title}",
                () => Actions?.ShowTask?.Invoke(duplicateOf.Id), new Thickness(4, 1, 4, 1), Brushes.Transparent, 6, ignoredWhen: ClickIgnored);
            original.ToolTip = $"Show this task: {duplicateOf.Title}";
            original.Margin = new Thickness(-10, -1, 6, 4);
            second.Children.Add(original);
        }
        // The run the words name (task 6467ebcd), one click from its log, drawn as the pull request links beside it are.
        // Only while the words are the run's: an unpicked comment's words take the header and the run is not what they say.
        // A link gh gave that is not a URL draws no button rather than one that throws on the click.
        if (mark is InboxMark.Idle or InboxMark.MergedNotRunning && row.NotPickedUp is null && row.WaitsForRuns?.Run is { HasValue: true } seenRun
            && Uri.TryCreate(seenRun.Value.Url, UriKind.Absolute, out var runUri))
        {
            var run = seenRun.Value;
            var runLabel = $"{(run.Name.Length > 0 ? run.Name : "CI")} run";
            var runLink = InboxButton(Text(runLabel, 12, InboxLook.Blue), runLabel,
                () => Actions?.OpenLink?.Invoke(row.Id, runUri), new Thickness(4, 1, 4, 1), Brushes.Transparent, 6, ignoredWhen: ClickIgnored);
            runLink.ToolTip = run.Url;
            runLink.Margin = new Thickness(0, 0, 6, 4);
            second.Children.Add(runLink);
        }
        // WHERE IT RUNS (Deskbar task c853011f, Petre on a page that named nothing: "where is it running? ... i want it shown
        // here"). Once a server is paired, a task whose live session runs on this PC names this PC in a quiet chip, left of
        // the workspace chip, since then a task's session can be on either machine. A task on a server is named once, by the
        // bright server chip above (Deskbar task d0db52bd: both used to draw, two identical chips). Nothing with no live
        // session, or with no server paired (everything runs here, so there is nothing to tell apart).
        if (PageMachineChip(row) is FrameworkElement machineChip) second.Children.Add(machineChip);
        if (InboxChip(row) is FrameworkElement chip)
        {
            chip.Margin = new Thickness(0, 0, 10, 4);
            second.Children.Add(chip);
        }
        // THE CHIP SAYS WHAT GITHUB LAST SAID (Deskbar task 86d66fb9). The user looked at a task whose pull request had merged,
        // saw its header read "Claude is idle", and took it for a bug ("it waits for merge, why idle?"). The header was right:
        // a merged pull request no longer waits for a merge, so the task is idle. The chip was the only place that could have
        // told the user why, and it showed the bare label. So it adds the state in words ("repo #12 · merged"), not in colour alone,
        // and greys a merged or closed one as the closed issue chip below does. A pull request GitHub has not been heard
        // about (PullRequestStates holds only known ones) draws the bare label in blue, as before. The accessible name follows
        // the visible text.
        row.PullRequests.ToList().ForEach(pr =>
        {
            var known = row.PullRequestStates.TryGetValue(pr.Key, out var prState);
            var chipText = InboxTabs.PullRequestChipLabel(pr, known ? prState : Maybe<PullRequestState>.None);
            var prInk = known && prState != PullRequestState.Open ? InboxLook.Ink2 : InboxLook.Blue;
            var link = InboxButton(Row(InboxMarks.Icon("pr", 13, prInk), Text(chipText, 12, prInk)), chipText,
                () => OpenPullRequest(row.Id, pr), new Thickness(4, 1, 4, 1), Brushes.Transparent, 6, ignoredWhen: ClickIgnored);
            // The task's own pull request is also watched for comments (PR comment watch): its Author thread draws no chip of
            // its own, so this chip's tooltip says so while the thread is live.
            link.ToolTip = pr.Url + (row.Issues.Any(i => i.Side == IssueSide.Author && i.Link.Key == pr.Key && !i.Closed) ? "\nWatched for comments" : "");
            link.Margin = new Thickness(0, 0, 6, 4);
            second.Children.Add(link);
        });
        // Its GitHub issues (task 4c1efc97), beside the pull requests and drawn the same way, so "repo#3" is one click from
        // its thread. A closed one is greyed: Deskbar no longer watches it. The tooltip says which end this is.
        // An Author thread (the task's own pull request, watched for comments) draws nothing here: the pull request chip above
        // is its chip. Any other pull request thread (one the session asked on, or one a colleague handed to this task, side
        // Picked, which is not in PullRequests either) draws a pull request chip, the same icon and look, so it reads as the
        // pull request it is.
        // The icon follows the thread's KIND alone, never its side (Deskbar task d9270294): it was "pr" only for an Asked pull
        // request, so stock#754, a pull request handed over (Picked), drew the issue icon and read as an issue.
        // A thread already drawn as one of the task's own pull requests above (a handed-over or asked pull request the session
        // then recorded with "task pr") draws no second chip.
        row.Issues.Where(issue => issue.Side != IssueSide.Author && row.PullRequests.All(p => p.Key != issue.Link.Key)).ToList().ForEach(issue =>
        {
            var ink = issue.Closed ? InboxLook.Ink2 : InboxLook.Blue;
            var link = InboxButton(Row(InboxMarks.Icon(ThreadIcon(issue.Link), 13, ink), Text(issue.Link.Label, 12, ink)), issue.Link.Label,
                () => Actions?.OpenLink?.Invoke(row.Id, new Uri(issue.Link.Url)), new Thickness(4, 1, 4, 1), Brushes.Transparent, 6, ignoredWhen: ClickIgnored);
            link.ToolTip = IssueTip(issue);
            link.Margin = new Thickness(0, 0, 6, 4);
            second.Children.Add(link);
        });
        if (pageInWindow) foreach (var extra in WindowStateRow(row)) second.Children.Add(extra);

        var top = new StackPanel();
        // A subtask's parent comes first, above the title (task 9106eaba, ParentBand).
        if (ParentBand(row) is { } parentBand) top.Children.Add(parentBand);
        // The task whose work fixed this one, and the tasks this one's work fixes, as loud as the parent (Deskbar task
        // 29187cc1, FixedByBand and FixesBand).
        if (FixedByBand(row) is { } fixedByBand) top.Children.Add(fixedByBand);
        if (FixesBand(row) is { } fixesBand) top.Children.Add(fixesBand);
        // The task fixing the red main this one's pull request waits on (Deskbar-reports #169, RedWithMainBand).
        if (RedWithMainBand(row) is { } redWithMainBand) top.Children.Add(redWithMainBand);
        top.Children.Add(first);
        top.Children.Add(second);
        // WHY IT CANNOT BE CHECKED (task 485ba96b, Petre: "state that the session has no access to logs or whatever else it
        // needs"): the session's reason, under the track, and what is left to him. Only while the delivery says Unchecked,
        // which carries the reason as its note ("Can't check the deploy: no access to …").
        if (mark == InboxMark.DeployUnchecked && row.Delivery.Unchecked)
        {
            var why = Text($"{row.Delivery.Note}. Check it yourself and close the task, or use {MarkDeployedText}.", 12, InboxLook.Ink2,
                FontWeights.Normal, new Thickness(36, 2, 10, 4));
            why.TextWrapping = TextWrapping.Wrap;
            AutomationProperties.SetName(why, "Why the deploy can't be checked");
            top.Children.Add(why);
        }
        if (CloseBlockers(row) is { } blockers) top.Children.Add(blockers);
        // The task's subtasks, every one of them, under the refusal that may name them (task f44b6ce4, SubtaskShelfOnPage).
        if (SubtaskShelfOnPage(row) is { } shelf) top.Children.Add(shelf);
        return new Border
        {
            Padding = new Thickness(8, 10, 10, 6),
            BorderBrush = InboxLook.Hairline,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = top,
        };
    }

    internal const string ParentBandTag = "page-parent-band";

    // A SUBTASK'S PARENT AT THE TOP OF ITS PAGE (task 9106eaba; Petre, on a subtask's page whose "↑ Subtask of" sat in
    // small grey at the head of the chat: "subtask of should be at the top of the page, loud and clear, not inside the
    // chat"; option A of https://claude.ai/artifact/BAizuY7gpBeMacdwxSm7kH). The chat's head is in the page's scrolling
    // body, which opens scrolled to its end, so on any chat taller than the page the parent was out of sight. So on a page
    // the parent is the first thing in the docked header, above the title, and the thread leaves its own entry out
    // (Thread, OnItsPage): a raised band with a blue edge down its left, "↑ SUBTASK OF" in blue capitals and the parent's
    // title in ink, a "›" at its end. The whole band is one button that does what the thread's entry did,
    // Actions.OpenParent: in the panel the parent's page (back to it when it is the page right under this one on the
    // stack, InboxFollowsSelection), in a task window the parent's own window. Named "Parent <title>" as that entry was.
    // Null for a task without a parent, or where nothing can open one.
    Button? ParentBand(TaskRowView row)
    {
        if (row.ParentId is not { } parentId || row.ParentTitle is not { } parentTitle || Actions?.OpenParent is not { } openParent) return null;
        var band = Band($"↑ {SubtaskOfText.ToUpperInvariant()}", InboxLook.Blue, parentTitle, $"Parent {parentTitle}", () => openParent(parentId));
        band.Tag = ParentBandTag;
        band.ToolTip = $"Open the parent task: {parentTitle}";
        return band;
    }

    internal const string FixedByBandTag = "page-fixed-by-band";
    internal const string FixesBandTag = "page-fixes-band";

    // THE TASK THAT FIXED THIS ONE, AT THE TOP OF ITS PAGE (Deskbar task 29187cc1; Petre, on a task another task's pull
    // request had fixed: "it needs to be linked at the top so i can see the task that fixed it. both tasks should mention
    // eachother"). The same band as the parent's (ParentBand), loud and above the title, with a green edge and "✓ FIXED BY"
    // in green: the fix is good news, and the colour keeps it apart from the blue parent band when a subtask has both. One
    // click shows the fixing task (Actions.ShowTask, as the thread's link lines do). Null for a task fixed by nothing.
    Button? FixedByBand(TaskRowView row)
    {
        if (row.FixedBy is not { } fixer || Actions?.ShowTask is not { } show) return null;
        var band = Band("✓ FIXED BY", InboxLook.Green, $"{fixer.Title} · {fixer.Status}", $"Fixed by {fixer.Title}", () => show(fixer.Id));
        band.Tag = FixedByBandTag;
        band.ToolTip = $"Show the task whose work fixed this one: {fixer.Title}";
        return band;
    }

    internal const string RedWithMainBandTag = "page-red-with-main-band";

    // A PULL REQUEST RED WITH MAIN, AT THE TOP OF ITS PAGE (Deskbar-reports #169). The task's pull request is red while its
    // main is red, and another task fixes main (RedMainWaits). Petre saw such a task's red pull request and asked why its
    // session ignored its CI, when the session had rightly left main's failure to the fix that waited for his merge. So the
    // page says it with the problem orange down the band's edge: "RED WITH MAIN" and the line's words ("fix Deskbar #1994
    // waits for your merge"), and the whole band shows the fixing task, whose page carries the merge ask. Merging that fix
    // is what unblocks this one; once main is green the watch wakes this task's session to rerun its checks
    // (RepoWatch.GreenNudges), and the band goes with the red main. Null for every other task.
    Button? RedWithMainBand(TaskRowView row)
    {
        if (row.RedWithMain is not { } wait || Actions?.ShowTask is not { } show) return null;
        var words = wait.FixLabel is { } fix
            ? $"fix {fix} {(wait.WaitsOnMerge ? "waits for your merge" : "is open")} · {wait.FixerTitle}"
            : $"{wait.FixerTitle} fixes main";
        // A merged task's release waits on the same fix (Deskbar-reports #172), so it gets the same band under its own name.
        var band = wait.Merged
            ? Band("⚠ RELEASE WAITS ON RED MAIN", ProblemInk, words, $"Release waits on red main: {words}", () => show(wait.FixerId))
            : Band("⚠ RED WITH MAIN", ProblemInk, words, $"Red with main: {words}", () => show(wait.FixerId));
        band.Tag = RedWithMainBandTag;
        band.ToolTip = wait.Merged
            ? $"This task's change is merged, and its release waits until main is green. Show the task fixing main: {wait.FixerTitle}"
            : $"This task's pull request is red while main is red. Show the task fixing main: {wait.FixerTitle}";
        return band;
    }

    // How many fixed tasks the Fixes band lists before it says how many more: the header is docked and never scrolls.
    const int FixesShown = 6;

    // THE TASKS THIS ONE'S WORK FIXES, AT THE TOP OF ITS PAGE (Deskbar task 29187cc1, the other half of "both tasks should
    // mention eachother"). A raised block with the same green edge as FixedByBand: "✓ FIXES" in green capitals, then one
    // line per fixed task, its title in ink and its status dim, each a button that shows that task. A finished one (closed
    // or Done, as the thread's link lines judge it) is dimmed, so what is still open stands out. Up to FixesShown lines,
    // then "and N more". Null for a task that fixes nothing.
    FrameworkElement? FixesBand(TaskRowView row)
    {
        if (row.Fixes.Count == 0 || Actions?.ShowTask is not { } show) return null;
        var lines = new StackPanel();
        lines.Children.Add(Text("✓ FIXES", 10.5, InboxLook.Green, FontWeights.Bold, new Thickness(4, 0, 0, 3)));
        row.Fixes.Take(FixesShown).ToList().ForEach(fixedTask =>
        {
            var text = new TextBlock { FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            text.Inlines.Add(new System.Windows.Documents.Run(fixedTask.Title.ReplaceLineEndings(" "))
                { Foreground = fixedTask.Finished ? InboxLook.Ink2 : InboxLook.Ink, FontWeight = FontWeights.SemiBold });
            text.Inlines.Add(new System.Windows.Documents.Run($" · {fixedTask.Status}") { Foreground = InboxLook.Ink2 });
            var line = InboxButton(text, $"Fixes {fixedTask.Title}", () => show(fixedTask.Id), new Thickness(4, 1, 4, 1), Brushes.Transparent, 5,
                ignoredWhen: ClickIgnored);
            line.Template = (ControlTemplate)FindResource("LinkButton");
            line.HorizontalAlignment = HorizontalAlignment.Stretch;
            line.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            line.ToolTip = $"Show this task: {fixedTask.Title}";
            lines.Children.Add(line);
        });
        if (row.Fixes.Count > FixesShown)
            lines.Children.Add(Text($"and {row.Fixes.Count - FixesShown} more", 11.5, InboxLook.Ink2, FontWeights.Normal, new Thickness(4, 1, 0, 0)));
        var block = new Border
        {
            Background = InboxLook.Raised,
            BorderBrush = InboxLook.Green,
            BorderThickness = new Thickness(3, 0, 0, 0),
            CornerRadius = new CornerRadius(0, 7, 7, 0),
            Padding = new Thickness(6, 5, 4, 5),
            Margin = new Thickness(2, 0, 0, 8),
            Child = lines,
            Tag = FixesBandTag,
        };
        AutomationProperties.SetName(block, "Fixes");
        return block;
    }

    // A band across the top of a page (ParentBand, FixedByBand): a raised button with a coloured edge down its left, the
    // caption in that colour's capitals, the title in ink cut to one line, a "›" at its end. The whole band is one button.
    Button Band(string captionText, Brush edge, string title, string automationName, Action click)
    {
        var caption = Text(captionText, 10.5, edge, FontWeights.Bold, new Thickness(0, 0, 8, 0));
        caption.VerticalAlignment = VerticalAlignment.Center;
        var go = Text("›", 15, edge, FontWeights.Normal, new Thickness(8, 0, 0, 0));
        go.VerticalAlignment = VerticalAlignment.Center;
        // The title takes what the caption and the "›" leave, cut with "…" (the full title is in the tooltip); a dock, as
        // OpenSubtaskLink's, because a horizontal stack would let a long title run past the header's edge.
        var name = Text(title.ReplaceLineEndings(" "), 13.5, InboxLook.Ink, FontWeights.SemiBold);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(caption, Dock.Left);
        DockPanel.SetDock(go, Dock.Right);
        var parts = new DockPanel { LastChildFill = true };
        parts.Children.Add(caption);
        parts.Children.Add(go);
        parts.Children.Add(name);
        // The blue edge is a border round the band's face, so the hover fill (InboxButton's) stays inside it.
        var face = new Border
        {
            BorderBrush = edge,
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(9, 5, 2, 5),
            Child = parts,
        };
        var band = InboxButton(face, automationName, click, new Thickness(0), InboxLook.Raised, 7, ignoredWhen: ClickIgnored);
        // ACROSS THE WHOLE HEADER, whatever the title's length (review): Flat's FlatButton template centres its content and
        // ignores HorizontalContentAlignment, so a short parent title drew a small chip in the middle. LinkButton is the
        // same template with the content stretched (the Stats view's task links use it). Its hover fills the button's own
        // background, which the raised face covers, so the face takes the hover fill itself here.
        band.Template = (ControlTemplate)FindResource("LinkButton");
        var bandFace = (Border)band.Content;
        band.MouseEnter += (_, _) => bandFace.Background = InboxLook.RaisedHot;
        band.MouseLeave += (_, _) => bandFace.Background = InboxLook.Raised;
        // Square at its left, where the blue edge runs, rounded at its right: a rounded corner would cut the edge short.
        bandFace.CornerRadius = new CornerRadius(0, 7, 7, 0);
        band.HorizontalAlignment = HorizontalAlignment.Stretch;
        band.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        band.Margin = new Thickness(2, 0, 0, 8);
        return band;
    }

    internal const string CloseBlockersTag = "page-close-blockers";
    internal const string PageSubtasksTag = "page-subtasks";
    internal const string OpenSubtaskLinkTag = "page-open-subtask";

    // How many subtask lines the header's shelf shows before it scrolls them: the header is docked and never scrolls, so
    // a parent with a dozen subtasks must not push the chat off the page.
    const int ShelfLines = 6;

    // One subtask link's height (its 20 DIP mark tile, task 35bdee23, and 1 DIP padding above and below), for the shelf's cap.
    const double ShelfLineHeight = 22;

    // THE REFUSAL, AT THE TOP (task 2106492b; Petre, on a finished parent's page after "Close task": "can't close because
    // it has a subtask? show the subtask clearly at the top and show me that message inside the task, not only on the
    // list"). The page used to draw the refusal (TaskRowView.Problem) first in its body, but the body opens scrolled to its
    // end, where the newest comments and the Close button are, so on any chat longer than the page the refusal sat above
    // the fold and only the list's line behind the page showed it. So it lives in the header, which is docked, in the
    // problem line's orange, whatever it is about (open subtasks, Claude still working, ...). The subtasks it may name
    // used to be listed here too, and only while closing was on the table; since task f44b6ce4 the header lists every
    // subtask at all times (SubtaskShelfOnPage), right under this block.
    // Null when there is no refusal. IN A TASK WINDOW the words are left to the window: TasksBoard.Report already puts a
    // refusal on the task on the window's own problem line, right above the page (TaskDetailWindow.InboxProblem), so
    // drawing it here too would show it twice.
    FrameworkElement? CloseBlockers(TaskRowView row)
    {
        if (pageInWindow || row.Problem is not { Length: > 0 } refusal) return null;
        var block = new StackPanel { Tag = CloseBlockersTag, Margin = new Thickness(36, 4, 10, 2) };
        AutomationProperties.SetName(block, "Refused");
        var words = ProblemOf(refusal);
        words.FontSize = 12.5;
        words.FontWeight = FontWeights.SemiBold;
        block.Children.Add(words);
        return new Border
        {
            // An orange rule down its left edge, so the block reads as one thing that stands in the way.
            BorderBrush = ProblemInk,
            BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(8, 2, 0, 2),
            Margin = new Thickness(0, 2, 0, 4),
            Child = block,
        };
    }

    // A TASK'S SUBTASKS AT THE TOP OF ITS PAGE (task f44b6ce4; Petre, on the page of a parent with five subtasks and 32
    // comments, whose header showed none of them: "this task seems to have subtasks that i can't see and should see at
    // the top, under the task description"). The page drew its subtasks in its body, under the description and at the
    // head of the thread, and the body opens scrolled to its newest comment, so on any chat taller than the page they were
    // out of sight, and nothing at the top said they existed. The header listed the open ones only while closing was on
    // the table (task 2106492b), on the reasoning that a working parent's header "would only grow". That was the wrong
    // trade: a parent's subtasks are part of what the task is, so the header now lists every one, always, and the body
    // no longer draws them (PageBody, and Thread on its page), so each shows once.
    //   * a caption, "N SUBTASKS", with how many are still open when some are closed;
    //   * each subtask a "[mark] title" link (OpenSubtaskLink, its Inbox mark's tile since task 35bdee23) that opens its page, or in a task window its own
    //     window; open ones first, closed ones after them, dimmed and struck through;
    //   * past ShelfLines of them the links scroll in a shelf of their own, so the docked header stays short.
    // Not under the description, as he put it: the description is the body's first part, which scrolls away with the
    // rest. The header is the top that stays in sight. Null for a task without subtasks.
    FrameworkElement? SubtaskShelfOnPage(TaskRowView row)
    {
        var subtasks = row.PageSubtasks;
        if (subtasks.Count == 0) return null;
        var block = new StackPanel { Tag = PageSubtasksTag, Margin = new Thickness(36, 4, 10, 2) };
        AutomationProperties.SetName(block, "Subtasks");
        var open = row.OpenSubtasks.Count;
        var caption = subtasks.Count == 1 ? "SUBTASK" : $"{subtasks.Count} SUBTASKS";
        block.Children.Add(Text(open == subtasks.Count ? caption : $"{caption} · {open} OPEN", 11, InboxLook.Ink3,
            FontWeights.SemiBold, new Thickness(0, 0, 0, 2)));
        var links = new StackPanel();
        subtasks.ToList().ForEach(sub => links.Children.Add(OpenSubtaskLink(sub)));
        block.Children.Add(subtasks.Count <= ShelfLines
            ? links
            : new ScrollViewer
            {
                Content = links,
                MaxHeight = ShelfLines * ShelfLineHeight,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            });
        return block;
    }

    // One subtask in the header: "↳ title · status", a click opening its page the way its line in the thread does.
    // A dock, not Row's horizontal stack: a stack measures its parts at any width, so a long title would never trim and
    // would run past the header's edge. The arrow keeps its room and one text block takes what is left, the title and the
    // status as two runs so the status sits right after the title, cut with an ellipsis (the full title in the tooltip,
    // with the subtask's status line under it when it has one). A closed subtask is dimmed and struck through, as a
    // closing line is: history, still a click away.
    //
    // THE MARK'S TILE IN FRONT (task 35bdee23; Petre, on a parent's page whose five subtasks read "↳ title · Waiting on
    // you": "show chips for subtasks, as in the main inbox"). Each subtask leads with a small copy of the tile its own
    // Inbox line wears (SubtaskTile: the "?" while it asks, the merge glyph, the spinner while Claude works, the tick when
    // finished), from the mark the board works out the way the Inbox does (TasksBoard.InboxMarkOf). The tile says the
    // state, so the "· Waiting on you" words after the title went: they cost the title its room and said less than the
    // mark (a status of "In progress" cannot tell working from idle from gone quiet). The mark's words are the tile's tip,
    // and the link's tip as well. A view with no mark (a SubtaskView built without one) keeps the "↳" and the words.
    //
    // ACROSS THE SHELF, NOT CENTRED (the same screenshot: every line started at a different x). InboxButton's FlatButton
    // template centres its content and ignores HorizontalContentAlignment, so each link sat in the middle of the shelf by
    // its own width, a short one far to the right. LinkButton is that template with the content stretched, as ParentBand
    // uses; its hover fills the button's background, transparent here, so the inner face needs no hover of its own.
    // The Inbox line's list (task acd0897e, SubtaskShelfOnLine) draws the same link and passes its own open: there is no
    // page to stack on, so the click opens the subtask's page from the list, as its own line's click would.
    Button OpenSubtaskLink(SubtaskView sub, Action? open = null)
    {
        var closed = sub.Status == TaskStatus.Closed;
        FrameworkElement lead = sub.Mark is { } mark
            ? SubtaskTile(mark, closed)
            : Text("↳", 12.5, InboxLook.Ink3, margin: new Thickness(0, 0, 6, 0));
        var title = Text("", 12.5, closed ? InboxLook.Ink3 : InboxLook.Ink, FontWeights.SemiBold);
        title.Inlines.Add(new Run(sub.Title) { TextDecorations = closed ? TextDecorations.Strikethrough : null });
        if (sub.Mark is null)
            title.Inlines.Add(new Run("  · " + TaskViews.StatusName(sub.Status)) { FontSize = 12, FontWeight = FontWeights.Normal, Foreground = InboxLook.Ink3 });
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(lead, Dock.Left);
        var parts = new DockPanel { LastChildFill = true };
        parts.Children.Add(lead);
        parts.Children.Add(title);
        // Named "Subtask <title>", as the thread's subtask entries and lines are, so it reads the same to a screen reader.
        var link = InboxButton(parts, $"Subtask {sub.Title}", open ?? (() => OpenSubtaskPage(sub.Id)), new Thickness(4, 1, 6, 1), Brushes.Transparent, 6, ignoredWhen: ClickIgnored);
        link.Template = (ControlTemplate)FindResource("LinkButton");
        link.Tag = OpenSubtaskLinkTag;
        link.HorizontalAlignment = HorizontalAlignment.Stretch;
        link.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        if (sub.Mark is { } state) AutomationProperties.SetItemStatus(link, InboxMarks.WordsOf(state));
        link.ToolTip = $"Open the subtask: {sub.Title}"
            + (sub.Mark is { } words ? $"\n{InboxMarks.WordsOf(words)}" : "")
            + (sub.StatusLine is { Length: > 0 } status ? $"\n{status}" : "");
        return link;
    }

    internal const string SubtaskTileTag = "page-subtask-tile";

    // A subtask's mark as a small tile (task 35bdee23): the Inbox line's MarkTile at a little over half its size, 20 DIP
    // with a 12 DIP icon, the same raised fill, glyph and ink, and the spinner turning while Claude works, as the line's does.
    // Only a picture: the link around it opens the subtask's page, so the tile has none of MarkTile's close or recheck
    // clicks (a click that closed a subtask from its parent's header would be too easy to make by mistake). 20 DIP and
    // the link's 1 DIP padding above and below keep a line at the shelf's ShelfLineHeight. A closed subtask's tile is dimmed with its struck-through title.
    static Border SubtaskTile(InboxMark mark, bool closed)
    {
        var icon = InboxMarks.Icon(InboxMarks.IconOf(mark), 12, InboxMarks.InkOf(mark), InboxLook.Raised, turning: mark == InboxMark.Working);
        var tile = new Border
        {
            Tag = SubtaskTileTag,
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(6),
            Background = InboxLook.Raised,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = closed ? 0.6 : 1,
            ToolTip = InboxMarks.WordsOf(mark),
            Child = Centred(icon),
        };
        AutomationProperties.SetName(tile, InboxMarks.WordsOf(mark));
        return tile;
    }

    // A pull request's link, opened the way a link in the task's text is (TasksBoard.OpenLink: the task's workspace first).
    void OpenPullRequest(Guid task, PullRequestLink pr)
    {
        Actions?.OpenLink?.Invoke(task, new Uri(pr.Url));
    }

    // An issue chip's tooltip (task 4c1efc97): its link, then which end this task is and whether Deskbar still watches it.
    // An asked pull request (a session commented on it) says so, and is "merged" or "closed" once it is no longer watched;
    // the stored thread only keeps that it closed, so a closed one reads "closed" (a merge reaches the task as its own line).
    /// <summary>The InboxMarks icon of a thread's chip: "pr" for a pull request, "issue" for an issue, by its kind alone.</summary>
    internal static string ThreadIcon(IssueLink thread) => thread.Kind == IssueKind.PullRequest ? "pr" : "issue";

    internal static string IssueTip(TaskIssue issue) =>
        $"{issue.Link.Url}\n"
        + (issue.Side switch
        {
            IssueSide.Filed => "Filed from this task",
            IssueSide.Asked => "Asked on from this task",
            // The task's own issue (task issue, spec docs/superpowers/specs/2026-12-10-task-issue-design.md).
            IssueSide.Briefing => "This task's issue, kept by Deskbar",
            // A pull request a colleague handed to this task (Claude inbox): its comments are replies to the task's answers.
            IssueSide.Picked when issue.Link.Kind == IssueKind.PullRequest => "Handed to this task",
            _ => "Picked up by this task",
        })
        + (issue.Closed ? ", closed" : issue.Side is IssueSide.Asked or IssueSide.Picked && issue.Link.Kind == IssueKind.PullRequest ? ", watched for replies" : ", watched for the other side's comments");

    /// <summary>The Tag of the brief's rendered text on a task's page, for the tests.</summary>
    internal const string PageBriefTag = "inbox-page-brief";

    // The brief block of a page (PageBody): the heading TaskDetailWindow.DrawBrief writes, and the text in a box that
    // takes clicks the way the page's description does (links open, text can be selected), in the page's ink.
    UIElement PageBrief(TaskRowView row, TaskBrief brief)
    {
        var block = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        block.Children.Add(new TextBlock
        {
            Text = $"Brief · {brief.At.ToLocalTime():d MMM yyyy HH:mm}",
            Foreground = InboxLook.Ink2,
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 0, 4),
        });
        var document = MarkdownBlocks.Render(brief.Text, LinkOpener(row.Id), taskOf: Actions?.TaskOf, openInNewWorkspace: NewWorkspaceOpener(row.Id));
        document.FontSize = 13;
        document.Foreground = InboxLook.Ink2;
        block.Children.Add(new RichTextBox
        {
            Tag = PageBriefTag,
            Document = document,
            IsReadOnly = true,
            // Hyperlinks inside a read-only box are clickable only with this set (PageBody's description says why).
            IsDocumentEnabled = true,
            Template = (ControlTemplate)FindResource("BareRichTextBox"),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = InboxLook.Ink2,
            Padding = new Thickness(0),
            Cursor = Cursors.Arrow,
        });
        return block;
    }

    FrameworkElement PageBody(TaskRowView row, InboxMark mark)
    {
        // The refusal is not drawn here any more: it is in the header (CloseBlockers, task 2106492b), which stays in sight.
        var body = new StackPanel { Margin = new Thickness(10, 8, 10, 10) };
        // HIS WORDS COME FIRST (task e487e2e6): the title he typed before a session shortened it, as his first message.
        if (FirstWordsBubble(row) is { } firstWords) body.Children.Add(firstWords);
        // The description in full, its pictures under it (TextOf's parts for an open line, uncut: the page has the room).
        if (row.Description.Length > 0)
        {
            // Voice notes: a kept recording's line (TaskAudio) out first, drawn as a play chip after the pictures.
            var heard = TaskAudio.Split(row.Description);
            var parts = TaskImages.Split(heard.Text);
            if (parts.Text.Length > 0)
            {
                var description = DescriptionBlock(row);
                description.Document.FontSize = 13;
                description.Document.Foreground = InboxLook.Ink2;
                description.Margin = new Thickness(0, 0, 0, 8);
                // LINKS CLICK ON A PAGE (task 2e21bddf, Petre: "links in here are not clickable; should be"). The box is
                // the List's (DescriptionBlock), made to take no hits so a press falls through to its line, whose own
                // hand-made hit test (DescriptionLinkAt) finds the link. A page has no line under its description, so
                // here the box takes the press itself, as a comment's bubble does: hits on, and IsDocumentEnabled, without
                // which WPF keeps every Hyperlink in a RichTextBox disabled (measured: IsEnabled false on both links of a
                // page's description). Focus and the arrow cursor follow the bubbles, so the text can also be selected
                // and copied the way a comment's can.
                description.IsHitTestVisible = true;
                description.IsDocumentEnabled = true;
                description.Focusable = true;
                description.Cursor = Cursors.Arrow;
                body.Children.Add(FullText(description, "description:" + row.Id, 13));
            }
            if (TaskImageRow.Of(StateDir, parts.Images, OpenImage) is { } pictures) body.Children.Add(pictures);
            if (Voice.VoicePlayChip.Row(StateDir, heard.Recordings, PanelVoiceLook) is { } recordings) body.Children.Add(recordings);
        }
        // THE SESSION'S BRIEF (final review F10, spec docs/superpowers/specs/2026-12-10-task-issue-design.md): what the task's
        // session wrote with `task brief`, its context and decisions, which also goes into the task's GitHub issue. Drawn
        // as the task window draws it (TaskDetailWindow.DrawBrief): under the description, a small "Brief · date" heading
        // in the same date style, then the text rendered as markdown, read only. A rewritten brief redraws the page
        // (InboxPageSignature carries its time).
        if (row.Brief is { } brief) body.Children.Add(PageBrief(row, brief));
        // THE QUESTION IS IN THE CHAT WHEN THE CHAT SHOWS IT (task 968c2216, on main): an ask writes the question into the
        // thread too, and an open line leaves it off while that comment is on show (DetailShown). The page follows the
        // same rule, so the question is never drawn twice: the bubble only for a question the chat does not carry (one
        // asked before questions went into the thread; since task 5ee182cf a page folds no comment away, ThreadComments),
        // and what is left of the detail ("no live session") as plain text.
        var shownDetail = DetailShown(row);
        if (shownDetail.Length > 0)
        {
            // The List's detail text (its links clickable, task 08cdb052), wrapped in full: an open row is never cut.
            var detail = DetailText(row, shownDetail);
            detail.FontSize = 13;
            detail.FontWeight = FontWeights.Normal;
            detail.Foreground = InboxLook.Ink;
            detail.TextWrapping = TextWrapping.Wrap;
            detail.TextTrimming = TextTrimming.None;
            // WAITING FOR HIS DEPLOY IS NOT A QUESTION (task 1565789d, DeployWait, option A): the session's hand-over
            // ("Redeploy the portal stack…") is drawn as an instruction under the page's track, with a rule down its left
            // edge, not in the amber question bubble.
            // On the page's own mark (review finding): a snoozed, went-quiet or permission page keeps its bubble.
            if (shownDetail == row.Detail && mark == InboxMark.WaitsForDeploy)
            {
                detail.Margin = new Thickness(10, 2, 0, 2);
                body.Children.Add(new Border
                {
                    BorderBrush = InboxLook.StrongLine,
                    BorderThickness = new Thickness(2, 0, 0, 0),
                    Margin = new Thickness(0, 2, 0, 10),
                    Child = detail,
                });
            }
            else if (row.Status == TaskStatus.WaitingOnYou && shownDetail == row.Detail)
                body.Children.Add(AskBubble(row, detail, QuestionBubbleTag, new Thickness(0, 2, 0, 10)));
            else
            {
                detail.Foreground = InboxLook.Ink2;
                detail.Margin = new Thickness(0, 0, 0, 10);
                body.Children.Add(detail);
            }
        }
        // NO SUBTASKS HERE (task f44b6ce4). The body used to list the subtasks the List draws under the parent here, and the
        // thread the rest, both above the fold of a long chat. The docked header lists every one now (SubtaskShelfOnPage),
        // so the body draws none of them, and Thread leaves its own out on a page.
        // Today's thread, every part of it, without the frame it has under a List line: the page is its frame.
        // In the Inbox's colours (ChatThread.Using): blue-black bubbles, not the List's warm ones (the PM's fix 3).
        UIElement thread;
        // Its row of buttons as the Inbox list's icon buttons (task 57191c84, ThreadActions), not the List look's words.
        threadOnPage = true;
        pageMark = mark;
        try
        {
            using (ChatThread.Using(ChatThread.InboxLook)) thread = Thread(row);
        }
        finally
        {
            threadOnPage = false;
            pageMark = null;
        }
        if (thread is Border frame)
        {
            frame.Background = Brushes.Transparent;
            frame.BorderThickness = new Thickness(0);
            frame.Padding = new Thickness(0);
            frame.Margin = new Thickness(0);
        }
        body.Children.Add(thread);
        return body;
    }

    // The question in a bubble with an amber edge, as the mockup's "Claude asks": its caption, the question's text and, when
    // the question came with answers, their buttons (TasksWindow.AnswerButtons.cs). Drawn above the chat for a question the
    // chat does not carry (PageBody). The question the chat does carry is a card at its own place in the chat (TasksWindow.QuestionCard.cs),
    // which shares this caption (AskCaption) and these colours (ChatThread.Message).
    Border AskBubble(TaskRowView row, TextBlock detail, string tag, Thickness margin)
    {
        var bubble = new StackPanel();
        bubble.Children.Add(AskCaption(row));
        detail.Margin = new Thickness(0, 5, 0, 0);
        bubble.Children.Add(detail);
        if (AnswerButtons(row.Id) is { } answers) bubble.Children.Add(answers);
        return new Border
        {
            Tag = tag,
            Background = InboxLook.AskFill,
            BorderBrush = InboxLook.AskEdge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 9, 12, 10),
            Margin = margin,
            Child = bubble,
        };
    }

    // The first row of a question's frame: the "ask" icon and the caption, "CLAUDE ASKS" for a Claude task, "WAITS ON YOU"
    // otherwise. The one place the words live, for AskBubble and for the question's card in the chat. `past`: the question is no
    // longer the live one (a past question's card in the chat, TasksWindow.QuestionCard.cs), so "CLAUDE ASKED" and "WAITED ON YOU".
    StackPanel AskCaption(TaskRowView row, bool past = false) =>
        Row(InboxMarks.Icon("ask", 13, InboxLook.Amber, InboxLook.AskFill),
            Text(row.Claudes ? past ? "CLAUDE ASKED" : "CLAUDE ASKS" : past ? "WAITED ON YOU" : "WAITS ON YOU", 11, InboxLook.Amber, FontWeights.SemiBold));

    // A finished task's last row: close it, or say it is not done yet in a comment.
    UIElement FinishedRow(TaskRowView row)
    {
        var close = InboxButton(Row(InboxMarks.Icon("checked", 14, InboxLook.Background), Text(CloseTaskPageText, 12.5, InboxLook.Background, FontWeights.SemiBold)),
            CloseTaskPageText, () => Actions?.Close(row.Id), new Thickness(12, 6, 14, 6), InboxLook.Ink, 15, ignoredWhen: ClickIgnored);
        close.ToolTip = "Close it: six seconds to undo";
        var notYet = InboxButton(Text(NotDoneYetText, 12.5, InboxLook.Ink2), NotDoneYetText, () =>
        {
            if (CommentBoxOf(row.Id) is { } box)
            {
                box.Focus();
                box.BringIntoView();
            }
        }, new Thickness(12, 6, 12, 6), Brushes.Transparent, 15, InboxLook.StrongLine, ClickIgnored);
        notYet.ToolTip = "Say what is missing in a comment: the session reads it";
        notYet.Margin = new Thickness(8, 0, 0, 0);
        var row2 = new StackPanel { Orientation = Orientation.Horizontal };
        // NO CLOSE WHILE A SUBTASK IS OPEN (task d73038e1): the board refuses that close, so the row does not offer it.
        // The subtasks it waits on are in the header's shelf; "Not done yet…" stays, with no gap before it.
        // Done subtasks close with it (task a718f630), so only the ones holding the close take the button away.
        if (row.CloseHeldBy == 0) row2.Children.Add(close);
        else notYet.Margin = new Thickness(0);
        row2.Children.Add(notYet);
        return new Border
        {
            Padding = new Thickness(10, 8, 10, 8),
            BorderBrush = InboxLook.Hairline,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = row2,
        };
    }
}
