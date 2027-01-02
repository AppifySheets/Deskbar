using CSharpFunctionalExtensions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE INBOX VIEW, THE WINDOW'S HALF (Deskbar task 740a2231, slice 1; design: the workspace's notes\tasks-inbox-design.md,
// section 4; the look is the picked mockup, notes\mockups\2026-11-26-tasks-redesign-round2\pick.html). A fourth view of
// the panel beside List, Matrix and Stats, drawn from the view's Inbox, which the board fills only while the Inbox is the
// view (TasksBoard.Inbox.cs). Display only, like the rest of this window: every click calls what the List calls.
//
//   THE FRAME   while the Inbox shows, the panel takes the mockup's colours (InboxLook), the toolbar's title line and chip
//               rows give way to the Inbox's header (InboxHeader), and the view switch moves to a footer (InboxFooter):
//                 1. "Tasks", then "+ New" (the new-task window, AddTaskWindow) and the panel's ×; the search box (today's,
//                    Ctrl+F too) sits under the header, always on show over the lines (task b14e4203, PaintSearchRow);
//                 2. the tabs, Needs you, Claude and Notes, then All (the three together), each with its mark and its
//                    count;
//                 3. "This workspace | Everywhere" (today's Current workspace checkbox, same memory), and Filter, which
//                    unfolds a sheet under the header holding today's chip rows, every one of them: the very Filters panel
//                    the toolbar draws (DrawFilters), moved into the sheet while the Inbox shows and back when it goes.
//               Then the manager's violet line and the problem line, all as today, then the lines.
//               Leaving the Inbox puts every one of these back as it was, so List, Matrix and Stats are drawn exactly as
//               before, but for the footer: that one stays, as the panel's foot in every view (PaintInboxChrome).
//   THE LINES   the chosen tab's lines under captions (TasksWindow.InboxLine.cs), drawn into the List's own panel (Rows),
//               so the drag, the click guard and the scroll work on them as they do on the List's. While the search box
//               has text, a search by id found a task, or Closed or Snoozed is the status filter, the tabs do not apply: one
//               list of the matches, and the three tab buttons dimmed.
public partial class TasksWindow
{
    /// <summary>For the tests: the Inbox's lines as last handed over, null while another view shows.</summary>
    internal InboxView? InboxShown => latest?.Inbox;

    /// <summary>For the tests: the tab on show.</summary>
    internal InboxTab InboxTabShown => inboxTab;

    /// <summary>For the tests: whether the Filter sheet is unfolded.</summary>
    internal bool InboxFilterSheetOpen => inboxFilterOpen;

    /// <summary>For the tests: the Inbox's header and footer as drawn (null outside the Inbox).</summary>
    internal UIElement? InboxHeaderShown => InboxHeader.Child;

    internal UIElement? InboxFooterShown => InboxFooter.Child;

    /// <summary>For the tests: whether the foot (the view switch row) is on show, in whatever view.</summary>
    internal bool InboxFooterOnShow => InboxFooter.Visibility == Visibility.Visible && InboxFooter.Child is not null;

    /// <summary>For the tests: whether the chip rows are in the Filter sheet (Inbox) or in the toolbar (every other view).</summary>
    internal bool FiltersInSheet => ReferenceEquals(Filters.Parent, inboxSheet);

    /// <summary>For the tests: whether the toolbar's title line (List / Matrix / Stats, "+ Add", ×) shows.</summary>
    internal bool ToolbarTitleShown => TitleLine.Visibility == Visibility.Visible;

    /// <summary>For the tests: whether the search row shows under the Inbox's header.</summary>
    internal bool InboxSearchShown => SearchRow.Visibility == Visibility.Visible;

    // The tab on show, the search row asked for by Ctrl+F on a page (on the list it always shows, PaintSearchRow), and the
    // Filter sheet unfolded: the window's own state, part of the redraw signature (InboxSignature), kept while the panel
    // is open.
    InboxTab inboxTab = InboxTab.NeedsYou;
    bool inboxSearchOpen;
    bool inboxFilterOpen;

    // Where the Filters panel lives in the toolbar, so it goes back there when the Inbox goes; and the sheet it moves into.
    Panel? filtersHome;
    readonly Border inboxSheet = new()
    {
        Tag = InboxSheetTag,
        Background = InboxLook.Sheet,
        BorderBrush = InboxLook.StrongLine,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(12),
        Padding = new Thickness(8, 8, 8, 4),
        Margin = new Thickness(0, 8, 0, 0),
    };

    internal const string InboxSheetTag = "inbox-filter-sheet";

    // The board's fill in List, Matrix and Stats (the XAML's), put back when the Inbox goes.
    static readonly Brush ListBoardFill = Frozen(0xFF, 0x1E, 0x1F, 0x24);

    /// <summary>A tab button's click, and for the tests.</summary>
    internal void ChooseInboxTab(InboxTab tab)
    {
        var another = tab != inboxTab;
        inboxTab = tab;
        // A tab picked, by him or by the window following him, means the person's own lines: the hosted filter goes off
        // (TasksWindow.Hosted.cs, task 9f4dc9a5), or the tab would still show only the other PC's sessions.
        hostedOnly = false;
        // The user picked a tab: a task just added is no longer followed into another (FollowAddedTask).
        inboxFollowed = null;
        // Another tab: the lines he closed on the one he left go with it (task 0469ea9b, TasksBoard.LineHold.cs). When there
        // were any, the board has just redrawn, the new tab included, so a second draw here would only repeat it.
        if (another && Actions?.LeftList?.Invoke() == true) return;
        RedrawInbox();
    }

    // A tab switch the window makes by itself, following his own action (a note he added, a task picked on the bar, a page
    // opened, a terminal brought forward): the list he closed lines in is off screen all the same, so they go as on a tab
    // he picked (task 0469ea9b, TasksBoard.LeftList). Told after the current step, not inside it: these run in the middle
    // of a draw or a page change, and the board's redraw must not re-enter it (CLAUDE.md, "Re-entrancy in the bar's
    // rebuild"). The board redraws only when there was a line to let go.
    void TabMovedFrom(InboxTab was)
    {
        if (was == inboxTab) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => Actions?.LeftList?.Invoke());
    }

    /// <summary>
    /// A kind button on the bar (task a0dabf4c, FloatingBar.KindButtons.cs): the Inbox's list (a task's page or the
    /// manager's left), on <paramref name="tab"/>, scrolled so the first of <paramref name="sections"/> on show is at the
    /// top; the top of the list when none is. The scroll waits for the layout the tab's redraw starts, at Loaded priority,
    /// so the captions it looks for exist and have their places.
    /// </summary>
    // A page is left the way Back leaves it (BackFromPage, step by step up a stack of subtask pages), so its task's thread
    // is folded on the board as Back folds it, rather than staying open for the List to show later; then whatever is left
    // (the manager's page) goes as LeaveInboxPage takes it. Pinned tasks sit above the Questions caption, so "questions"
    // scrolls them out of view; the press asked for the questions, and the Pinned section is a scroll up.
    internal void ShowInboxSection(InboxTab tab, IReadOnlyList<InboxSection> sections)
    {
        if (latest?.Inbox is null) return;
        while (inboxPage is not null) BackFromPage();
        if (InboxPage.Visibility == Visibility.Visible) LeaveInboxPage();
        inboxRevealPending = null;
        ChooseInboxTab(tab);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var ids = sections.Select(SectionId).ToHashSet();
            var caption = Rows.Children.OfType<FrameworkElement>().FirstOrDefault(c => ids.Contains(AutomationProperties.GetAutomationId(c)));
            if (caption is null) Scroller.ScrollToTop();
            else Scroller.ScrollToVerticalOffset(Math.Max(0, caption.TranslatePoint(new Point(0, 0), Rows).Y));
        });
    }

    // A section caption's automation id, which ShowInboxSection finds it by (the Tag is the keys' "task-group" already).
    internal static string SectionId(InboxSection section) => $"inbox-section-{section}";

    // The window's own Inbox state changed (a tab, the sheet, the search row): drawn again from the latest view, which the
    // signature now tells apart. Present, so a menu or a press in flight holds it as it holds any redraw.
    void RedrawInbox()
    {
        if (latest is not null) Present(latest);
    }

    // The frame for this view, both ways (see the header). Called on every draw, Stats' included, after the draw has set
    // the search row and the chip rows for List, Matrix and Stats, so this has the last word while the Inbox shows.
    void PaintInboxChrome(TasksView view)
    {
        var on = view.Inbox is not null;
        Background = on ? InboxLook.Background : ListBoardFill;
        Board.Background = Background;
        InboxHeader.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        // THE FOOT IS THE SAME IN EVERY VIEW (the owner, of the Inbox's "Inbox | List | Stats" row: "put this on the bottom
        // of the list as well"). The one control, InboxFooterOf, at the bottom of List, Matrix and Stats too, with the view
        // on show on its pill; its clicks are the Inbox's own. It is also now the List's one way into the Inbox: the
        // toolbar's Inbox chip this PR had added is gone, so the Inbox has one entry and the toolbar is main's again
        // (List, Matrix, Stats, "+ Add", ×). That is why the foot shows for everyone, the Inbox left for the List included:
        // the Inbox is the default (TasksPanelState.Inbox), and someone who has left it can only find it again here. Only a
        // window with no controller that can show the Inbox (Actions.ShowInbox unset: the tests' bare windows) draws no
        // foot outside the Inbox, as it drew no Inbox chip. An open Inbox page still hides it (DrawInboxPage).
        var foot = on || Actions?.ShowInbox is not null;
        InboxFooter.Visibility = foot ? Visibility.Visible : Visibility.Collapsed;
        TitleLine.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        filtersHome ??= Filters.Parent as Panel;
        if (on && Filters.Parent == filtersHome)
        {
            filtersHome!.Children.Remove(Filters);
            inboxSheet.Child = Filters;
        }
        else if (!on && Filters.Parent != filtersHome && filtersHome is not null)
        {
            inboxSheet.Child = null;
            filtersHome.Children.Add(Filters);
        }
        PaintSearchRow(on);
        if (!on)
        {
            InboxHeader.Child = null;
            // The Inbox draws its own foot in DrawInbox; every other view gets it here.
            InboxFooter.Child = foot ? InboxFooterOf(view) : null;
            EmptyText.Foreground = HeaderInk;
            inboxFollowed = null;
            inboxRevealPending = null;
            LeaveInboxPage();
        }
    }

    // THE SEARCH ROW IS ALWAYS THERE IN THE INBOX'S LIST (task b14e4203, the owner: "keep the search field always
    // showing"). It used to hide behind a search button in the header and come out on a click or Ctrl+F, so every search
    // took a click before the typing; now it sits under the header whenever the list does, and the button is gone.
    // The toolbar it lives in stays in place, focusable (FocusBoard puts the keyboard there), and in the Inbox holds only
    // this row. A task's page and the manager's page hide the row while it is empty, as they hide the header above it:
    // a page has its own top row (Back, the title), and an empty box over it would only take room. With text the row
    // stays over a page too, so the search a page was opened from is still in sight, and Ctrl+F on a page brings it
    // back (inboxSearchOpen, ShowInboxSearch). Called by PaintInboxChrome, and again at the end of DrawInbox, because
    // the page's draw can close the page (its thread folded elsewhere) after the chrome was painted for it.
    // A task's page or the manager's page is over the list.
    bool OnInboxPage => inboxPage is not null || managerPage;

    void PaintSearchRow(bool on)
    {
        var onPage = OnInboxPage;
        var searching = on && (!onPage || inboxSearchOpen || SearchBox.Text.Length > 0);
        if (on) SearchRow.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        SearchRow.Margin = on ? new Thickness(0) : new Thickness(0, 6, 0, 0);
        // With the row hidden (on a page) the toolbar takes no room at all: no padding, no hairline.
        Toolbar.Padding = !on ? new Thickness(10, 8, 10, 8) : searching ? new Thickness(12, 8, 12, 8) : new Thickness(0);
        Toolbar.BorderThickness = !on || searching ? new Thickness(0, 0, 0, 1) : new Thickness(0);
        Toolbar.BorderBrush = on ? InboxLook.Hairline : ThreadEdge;
    }

    // Everything the Inbox's own state adds to what is drawn, for the redraw signature: the tab, the search row, the sheet,
    // the page, the filters' count, and each line's tab, mark, time and small marks, and its cost (task b6afd4f1).
    string InboxSignature(TasksView view) =>
        view.Inbox is not { } inbox ? ""
        : $"inbox|{inboxTab}|{inboxSearchOpen}|{inboxFilterOpen}|{inboxPage}|{view.FiltersOn}|{inbox.Tabbed}|{view.MatrixAllowed}|"
          // The scope buttons' names (task 6f96cb6e): a desktop switch under Everywhere changes them with no line moving.
          + $"{view.HereName}|{view.HereGroup}|"
          // The machine chips (task 5602b339): a session starting on a server changes a count with no line moving.
          + $"{string.Join(',', view.Machines)}|"
          // The people chips (Deskbar task 8de0db06): a name learned or a count changes with no line on show moving.
          + $"{string.Join(',', view.People)}|"
          // How many closed tasks the list leaves out (Deskbar task 43592bc5): deleting one of those moves no line on show.
          + $"{view.ClosedNote}|"
          // The hiding filters' chips and the cards' "of N" (task e11a8854): a total can move with no line on show moving.
          + $"{string.Join(',', view.HidingFilters.Select(c => c.Label))}|{string.Join(',', (view.InboxTotals ?? new Dictionary<InboxTab, int>()).Select(t => t.Value))}|"
          // The held subtasks with no line (task 75f36dbb): the Claude card's chip can change with no line on show moving.
          + $"{view.FoldedHeld.Limit},{view.FoldedHeld.Machine},{view.FoldedHeld.Queued},{view.FoldedHeld.Alarm}|"
          // The alarm's share of the red count (task 45dfd9b3): a status line's words change the tooltip, not a line's mark.
          + $"{view.AlarmHeld}|"
          // The held tasks the card names and opens (task 55a33d1d): a folded subtask held in place of another, or a held
          // task renamed, changes the tooltip and the click with no count moving.
          + $"{string.Join(',', view.HeldTasks.Select(t => $"{t.Id}{t.Mark}{t.Title}"))}|"
          // The folded workspaces (task 3bec9b6d): a caption's click moves no line in the view, only what is drawn.
          + $"{string.Join(',', FoldedFor(view).Folded.Order())}|"
          // The projects' lines (InboxProjects): a rename, or a waiting task moving to another tab, changes a line's words.
          + $"{string.Join(',', view.Projects.Select(ProjectSignature))}|"
          // The sleeping projects' quiet lines and the weekend ticks (Deskbar task c6dc34b6).
          + $"{SleepingSignature(view)}|"
          // Which project each workspace is in (task 6ebd2701, Petre: "added BackendAPITasks, but inbox doesn't move it to
          // the correct org immediately without a restart"). A workspace joining or leaving a project can leave every line
          // in the same order with the same Group (the workspace's block already sat right after the project's last one),
          // and no project's counts change, so nothing else here differs; yet the drawing reads this map to decide which
          // caption the block sits under and whether the project's fold hides it (GroupOfFor).
          + $"{string.Join(',', view.ProjectOfWorkspace.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}>{kv.Value}"))}|"
          + string.Join(',', inbox.Lines.Select(l => $"{l.Id}{l.Tab}{l.Section}{l.Mark}{l.Since:O}{l.Nested}{l.Linked}{l.Group}"))
          // The Recent tab's lines (task 21476d41): midnight moves a line from "Today" to "Yesterday" with no other
          // line changing, so their sections are part of the signature too. Since task 2a38121c a copy's time is its
          // latest activity, and his comment moves it with no line of the other tabs changing: the time counts too.
          + "|" + string.Join(',', inbox.Recent.Select(l => $"{l.Id}{l.Section}{l.Since:O}"))
          + "|" + string.Join(',', view.Groups.SelectMany(g => g.Rows).Select(r => $"{r.PullRequests.Count}{r.Description.Length}{r.Cost?.Dollars}"))
          + InboxPageSignature(view) + ManagerPageSignature() + HostedSignature(view);

    // The Inbox in place of the List (DrawRows has emptied the lines' panel and every per-line table before this): the
    // header, the footer, then the chosen tab's lines under their captions, or the task's page over them.
    void DrawInbox(TasksView view)
    {
        var inbox = view.Inbox!;
        matrixShown = false;
        MatrixGrid.Visibility = Visibility.Collapsed;
        inboxTimes.Clear();
        projectTimes.Clear();
        inboxLines.Clear();
        // A task just added and followed, moved to another tab since (TasksWindow.InboxLine.cs): that tab, before the
        // header and the lines are drawn for the one on show.
        FollowAddedTask(view, inbox);
        ForgetHostedOnly(view);
        InboxHeader.Child = InboxHeaderOf(view, inbox);
        InboxFooter.Child = InboxFooterOf(view);
        var rows = view.Groups.SelectMany(g => g.Rows).ToDictionary(r => r.Id);
        // Under the hosted filter (task 9f4dc9a5, TasksWindow.Hosted.cs) none of the person's own lines is drawn: only the
        // hosted section below.
        var lines = HostedOnlyNow(view) ? Array.Empty<InboxLine>()
            : (inbox.Tabbed ? inbox.In(inboxTab) : inbox.Lines).Where(l => rows.ContainsKey(l.Id)).ToArray();
        var captions = new List<string>();
        var folded = FoldedNow(view);
        // WORKSPACE FIRST, THEN THE SECTIONS (task f99d70e7; InboxWorkspaceGroups has the why). Grouped under "Everywhere",
        // each workspace's lines come as one block: the workspace's caption (WorkspaceCaption), then its sections, each
        // under a smaller caption indented beneath it (SectionCaption, underWorkspace), counting that workspace's lines
        // only. Ungrouped (one workspace on show, "By workspace" unticked), or with every line of one workspace, no
        // workspace caption is drawn and the sections are the top-level captions, as before. Pinned lines carry no
        // workspace, so their caption stays a top-level one above the first workspace.
        // The Recent tab (task 21476d41) draws no nesting: its parent may not be in the tab, so a subtask is its own line
        // with the parent named in front of its title ("↳ Parent › title", which ParentTitle gives every subtask).
        TaskRowView Drawn(InboxLine line) =>
            inbox.Tabbed && inboxTab == InboxTab.Recent && rows[line.Id].Nested ? rows[line.Id] with { Nested = false } : rows[line.Id];
        // THE SUBTASKS DRAWN RIGHT UNDER THEIR PARENT (task 1e2cae2b, "one subtask is enough"): a nested line always comes
        // right after its parent, in its block (InboxTabs, InboxWorkspaceGroups), so the parent's list of subtasks leaves
        // these out (SubtaskShelfOnLine). Worked out before the loop, since the parent's line is drawn before them.
        // THE BAR'S GROUPS OVER THE WORKSPACES (task 0392de7b, TasksWindow.InboxGroups.cs): a folded group hides every
        // member's caption and lines, so "hidden" reads the workspace's fold and its group's.
        var groupOf = GroupOfFor(view);
        bool Hidden(InboxLine l) => InboxWorkspaceGroups.Folded(l, folded, groupOf);
        // A project's line is drawn even when its project is the only one in the tab (InboxProjects): it is the only way
        // to fold the project again, and it carries the counts, the do-next list and the actions.
        bool IsProject(Guid group) => view.Projects.Any(p => p.Project == group);
        Maybe<Guid> GroupOfLine(InboxLine l) => l.Group is { HasValue: true, Value: var ws } ? groupOf(ws) : Maybe<Guid>.None;
        var drawnBelow = lines.Where(l => !Hidden(l) && Drawn(l).Nested).Select(l => l.Id).ToHashSet();
        var underWorkspace = false;
        // Every workspace caption drawn, by its place in Rows, for the sticky copy (TasksWindow.StickyCaption.cs), and
        // every group caption's place, where the block above it ends.
        var drawnCaptions = new List<(int Index, InboxWorkspaceRun Run, bool Folded)>();
        var groupCaptions = new List<int>();
        // The rails down the left edge (TasksWindow.InboxGroups.cs): opened at each caption, closed at the next.
        var rails = new RailRecorder(Rows.Children);
        // A workspace caption right under its group's caption draws no hairline: the group's caption already parts it.
        var afterGroupCaption = false;
        // HOW MANY CLOSED TASKS THE LIST LEAVES OUT (Deskbar task 43592bc5), above its first line: a search and the Open and
        // closed filter draw one flat list with no section captions, so the note is a line of its own. At the top, because
        // the closed tasks come last and a note under 200 of them would not be read.
        if (view.ClosedNote.Length > 0 && lines.Length > 0) Rows.Children.Add(ClosedNoteLine(view.ClosedNote));
        foreach (var (line, index) in lines.Select((l, i) => (l, i)))
        {
            if (inbox.Tabbed && InboxWorkspaceGroups.GroupCaptionAt(lines, index, groupOf, folded, IsProject) is { HasValue: true, Value: var groupRun })
            {
                var foldedGroup = folded.Contains(groupRun.Group);
                rails.EndAll(Rows.Children.Count);
                groupCaptions.Add(Rows.Children.Count);
                // A project's line (Core's InboxProjects) in a group caption's place, with its counts, do-next and actions.
                Rows.Children.Add(view.Projects.TryFirst(p => p.Project == groupRun.Group) is { HasValue: true, Value: var project }
                    ? ProjectCaption(view, project, groupRun, foldedGroup, Rows.Children.Count > 0)
                    : GroupCaption(view, groupRun, foldedGroup, Rows.Children.Count > 0));
                // The group's line runs beside its members' blocks, under its caption; a folded group has none to run by.
                if (!foldedGroup) rails.StartGroup(Rows.Children.Count, groupRun.Group, GroupPlace(view, groupRun.Group).Map(p => p.Colour).GetValueOrDefault(null));
                // Only an open group is followed by its first member's caption; after a folded one comes the next block,
                // which keeps its hairline (review finding).
                afterGroupCaption = !foldedGroup;
                underWorkspace = false;
            }
            // Behind a folded group: not its members' captions, their sections or their lines; its caption stands for them.
            if (GroupOfLine(line) is { HasValue: true, Value: var lineGroup } && folded.Contains(lineGroup)) continue;
            if (inbox.Tabbed && InboxWorkspaceGroups.CaptionAt(lines, index, folded) is { HasValue: true, Value: var run })
            {
                var foldedRun = folded.Contains(InboxWorkspaceGroups.FoldKey(run.Workspace));
                rails.EndWorkspace(Rows.Children.Count);
                // A workspace on its own after a group's members ends the group's line.
                if (rails.OpenGroup is { } open && GroupOfLine(line) != open) rails.EndGroup(Rows.Children.Count);
                drawnCaptions.Add((Rows.Children.Count, run, foldedRun));
                rails.StartWorkspace(Rows.Children.Count, WorkspaceRailColour(view, run.Workspace));
                Rows.Children.Add(WorkspaceCaption(view, run, foldedRun, Rows.Children.Count > 0 && !afterGroupCaption));
                afterGroupCaption = false;
                underWorkspace = true;
            }
            // A line outside every workspace block (pinned, or the lines not grouped) is drawn at the top level again.
            else if (line.Group is null)
            {
                underWorkspace = false;
                rails.EndAll(Rows.Children.Count);
            }
            // A folded workspace's lines and their section captions are not drawn at all (task 3bec9b6d): only the
            // workspace's caption above stands for them, with its summary. The Recent tab's copies have no workspace
            // (InboxView.Recent), so a fold never hides a task just added there. A folded With others (Deskbar task
            // f61c239a) hides its lines only: its own caption, drawn next, is what unfolds it.
            var foldedSection = InboxWorkspaceGroups.FoldedBySection(line, folded);
            if (!foldedSection && InboxWorkspaceGroups.Folded(line, folded)) continue;
            if (inbox.Tabbed && InboxWorkspaceGroups.SectionAt(lines, index) is { HasValue: true, Value: var section })
            {
                captions.Add(InboxTabs.CaptionOf(section.Section).Caption);
                Rows.Children.Add(InboxWorkspaceGroups.SectionFoldKey(section.Section) is { HasValue: true, Value: var key }
                    ? FoldingSectionCaption(section, key, foldedSection, Rows.Children.Count > 0)
                    : SectionCaption(section.Section, section.Count, Rows.Children.Count > 0, underWorkspace));
            }
            if (foldedSection) continue;
            var row = Drawn(line);
            closing[row.Id] = row.Closing;
            Rows.Children.Add(InboxLineOf(row, line, drawnBelow));
        }
        // The grouped lines end here: the hosted sessions below belong to no workspace caption, and have no rail.
        rails.EndAll(Rows.Children.Count);
        RecordInboxRails(rails.Spans);
        RecordStickyRuns(drawnCaptions, groupCaptions, Rows.Children.Count, view);
        // The projects asleep now, one quiet line each (Deskbar task c6dc34b6, TasksWindow.Projects.cs). The Inbox's other
        // tabs keep them too: the org is away whichever tab is on show.
        DrawSleepingProjects(view);
        // The sessions this PC runs for another PC, after the owner's own lines (TasksWindow.Hosted.cs, task ee0bf0c4).
        DrawHosted(view, inbox);
        Headers = captions;
        // THE LINES DRAWN, IN THEIR ORDER, as the List's Keys are (the tester's M1): F2 edits the selected line only when
        // it is on show (EditSelected reads Keys), so a selection in another tab is no longer renamed with no editor
        // drawn, which held every redraw (MustWait) until Esc. A folded workspace's lines are not drawn, so they are not
        // keys either, and the arrow keys step over them (task 3bec9b6d).
        Keys = lines.Where(l => !Hidden(l)).Select(l => l.Id).ToArray();
        // Which Inbox lines moved, in the order they are drawn here (NoteLinesMoved, Deskbar task 929c1ed3). Above them all:
        // the tab, the manager line, and the page open over the list (closing it puts every line back under the pointer).
        // Each line adds its section and workspace (the captions drawn above the next) and its shelf of subtasks listed on
        // it (SubtaskShelfOnLine: one added, closed or gone in another tab changes the line's height). A folded workspace's
        // hidden lines are in the chain too, unstamped: its caption comes with its first line and goes with its last.
        NoteLinesMoved(HashCode.Combine(inboxTab, view.Stats is null && view.ManagerAsks is not null, inboxPage, managerPage), matrix: false,
            lines.Select(l => (l.Id, $"{Hidden(l)}{l.Section}{l.Group}{LineOwnPart(Drawn(l))}"
                + string.Join(',', Drawn(l).PageSubtasks.Select(sub => $"{sub.Id}{sub.Status}")), Shown: !Hidden(l))));
        EmptyText.Text = !inbox.Tabbed || view.Groups.All(g => g.Rows.Count == 0) ? view.EmptyText : EmptyTabText(inboxTab);
        EmptyText.Foreground = InboxLook.Ink3;
        // Not over the hosted section either: an empty tab of his own with sessions drawn below is not an empty list.
        EmptyText.Visibility = lines.Length == 0 && HostedRowsShown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PaintColumnHeader(false, view.Sort);
        PaintInboxSelection();
        ApplyInboxGlow();
        ApplyInboxReveal(); // a terminal in front that switched the tab (TasksWindow.InboxPage.cs, InboxFollowsSelection)
        // The manager's page (task 6c4c067f, TasksWindow.ManagerPage.cs) in a task page's place while it is open.
        if (managerPage) DrawManagerPage();
        else DrawInboxPage(view);
        // The page decided above (opened, kept or closed): the search row follows it (PaintSearchRow).
        PaintSearchRow(true);
    }

    static string EmptyTabText(InboxTab tab) => tab switch
    {
        InboxTab.NeedsYou => "Nothing needs you.",
        InboxTab.Claude => "Claude is not on any of these.",
        InboxTab.Notes => "No notes here. \"+ New\" writes a new task.",
        // All is empty only when the other three are, which the view's own empty text says first (DrawInbox reads it when
        // no group has a row); this is for a filter that leaves the groups but none of their lines on show.
        // Recent (task 21476d41) lists only what he added in the last week, so an empty one says that, not "nothing here".
        InboxTab.Recent => $"Nothing you opened, wrote to or added in the last {InboxRecent.Days} days. \"+ New\" writes a new task.",
        _ => "Nothing here. \"+ New\" writes a new task.",
    };

    // --- the header --------------------------------------------------------------------------------------------------

    /// <summary>The automation name of a machine chip in the Inbox's workspace row (Deskbar task 5602b339), for the tests.</summary>
    internal static string MachineChipName(string machine) => $"Tasks running on {machine}";

    // One machine chip of the workspace row (see InboxHeaderOf): the name and the count, outlined, filled while on.
    Button MachineChipButton(MachineChip chip)
    {
        var button = InboxButton(Row(Text(chip.Name, 12, chip.On ? InboxLook.Ink : InboxLook.Ink2),
                Text(chip.Count.ToString(), 12, InboxLook.Ink, FontWeights.SemiBold, new Thickness(5, 0, 0, 0))),
            MachineChipName(chip.Name), () => PickMachine(chip), new Thickness(8, 3, 8, 3),
            chip.On ? InboxLook.Raised : Brushes.Transparent, 9, InboxLook.StrongLine);
        // Spaced on both sides vertically too: wrapped under the switch, a chip must not touch it.
        button.Margin = new Thickness(6, 2, 0, 2);
        button.VerticalAlignment = VerticalAlignment.Center;
        button.ToolTip = chip.On
            ? $"Showing only the tasks running on {chip.Name}. Click to show every task."
            : $"{chip.Count} {(chip.Count == 1 ? "task runs" : "tasks run")} on {chip.Name}. Click to list only those.";
        AutomationProperties.SetItemStatus(button, chip.On ? "checked" : "unchecked");
        return button;
    }

    // A machine chip's click (see MachineChipButton). Turning one on also turns to All: its number counts the machine's tasks
    // on every tab (review of task 5602b339), and on Needs you or Notes the click would show only part of them.
    void PickMachine(MachineChip chip)
    {
        // A machine chip is about the person's own tasks: the hosted filter (task 9f4dc9a5) gives way to it.
        hostedOnly = false;
        Actions?.FilterMachine?.Invoke(chip.Machine);
        if (!chip.On && inboxTab != InboxTab.All) ChooseInboxTab(InboxTab.All);
    }

    /// <summary>The automation name of a person's chip in the Inbox's header (Deskbar task 8de0db06), for the tests.</summary>
    internal static string PersonChipName(string name) => $"Tasks with {name}";

    /// <summary>The automation name of the "+N" chip that lists the people the row has no room for.</summary>
    internal const string MorePeopleName = "More people";

    // How many people the row draws before the rest go behind "+N": about two rows of first names at the panel's usual width.
    const int PeopleDrawn = 8;

    // THE PEOPLE ROW (Deskbar task 8de0db06, Petre: "give me a filter by person's name that's with others at the top of the
    // bar"; Core's PersonFilter has the rules): "With", then a chip per person with their first name and how many tasks they
    // are on. A click lists only those, a second one every task. Its own row, under the workspace switch, since names wrap.
    UIElement PeopleRow(IReadOnlyList<PersonChip> people)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var with = Text("With", 12, InboxLook.Ink3, FontWeights.Normal, new Thickness(2, 0, 0, 0));
        with.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(with);
        var (drawn, rest) = PersonFilter.Split(people, PeopleDrawn);
        drawn.ToList().ForEach(p => row.Children.Add(PersonChipButton(p)));
        if (rest.Count > 0) row.Children.Add(MorePeopleButton(rest));
        return row;
    }

    // One person's chip, drawn as a machine chip is (MachineChipButton): the name and the count, outlined, filled while on.
    Button PersonChipButton(PersonChip chip)
    {
        var button = InboxButton(Row(Text(chip.Name, 12, chip.On ? InboxLook.Ink : InboxLook.Ink2),
                Text(chip.Count.ToString(), 12, InboxLook.Ink, FontWeights.SemiBold, new Thickness(5, 0, 0, 0))),
            PersonChipName(chip.Name), () => PickPerson(chip), new Thickness(8, 3, 8, 3),
            chip.On ? InboxLook.Raised : Brushes.Transparent, 9, InboxLook.StrongLine);
        button.Margin = new Thickness(6, 2, 0, 2);
        button.VerticalAlignment = VerticalAlignment.Center;
        button.ToolTip = chip.On
            ? $"Showing only the tasks with {chip.Full}. Click to show every task."
            : $"{chip.Count} {(chip.Count == 1 ? "task" : "tasks")} with {chip.Full}, waiting on you or on them. Click to list only those.";
        AutomationProperties.SetItemStatus(button, chip.On ? "checked" : "unchecked");
        return button;
    }

    // The "+N" chip: a menu of the people with the fewest tasks. One picked there is drawn in the row from then on.
    Button MorePeopleButton(IReadOnlyList<PersonChip> rest)
    {
        Button? button = null;
        button = InboxButton(Text($"+{rest.Count}", 12, InboxLook.Ink2), MorePeopleName, () =>
        {
            var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
            rest.ToList().ForEach(p => menu.Items.Add(Item($"{p.Full}  {p.Count}", () => PickPerson(p))));
            OpenMenu(menu);
        }, new Thickness(8, 3, 8, 3), Brushes.Transparent, 9, InboxLook.StrongLine);
        button.Margin = new Thickness(6, 2, 0, 2);
        button.VerticalAlignment = VerticalAlignment.Center;
        button.ToolTip = "More people you have tasks with";
        return button;
    }

    // A person's chip clicked. Turning one on also turns to All, as a machine chip does (PickMachine): its number counts the
    // person's tasks on every tab, and the ones waiting on them are listed in All alone.
    void PickPerson(PersonChip chip)
    {
        hostedOnly = false;
        Actions?.FilterPerson?.Invoke(chip.Login);
        if (!chip.On && inboxTab != InboxTab.All) ChooseInboxTab(InboxTab.All);
    }

    UIElement InboxHeaderOf(TasksView view, InboxView inbox)
    {
        var header = new StackPanel();
        // 1. "Tasks", then search, "+ New" and the ×, right to left in the dock.
        var top = new DockPanel { Height = 30, LastChildFill = true };
        var close = GlyphButton("x", ClosePanelText, () => Actions?.ClosePanel(), "Close the tasks panel");
        var add = InboxButton(Row(InboxMarks.Icon("plus", 14, InboxLook.Ink), Text("New", 12.5, InboxLook.Ink, FontWeights.SemiBold)),
            "New", () => Actions?.OpenNewTask?.Invoke(), new Thickness(8, 0, 11, 0), InboxLook.Raised, 9);
        add.Height = 30;
        add.Margin = new Thickness(4, 0, 4, 0);
        add.ToolTip = "Write a new task in its own window (Shift+N)";
        // No search button here any more: the search row under the header is always on show (PaintSearchRow).
        new[] { close, add }.ToList().ForEach(b =>
        {
            DockPanel.SetDock(b, Dock.Right);
            top.Children.Add(b);
        });
        top.Children.Add(new TextBlock { Text = "Tasks", FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = InboxLook.Ink, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 0, 0) });
        header.Children.Add(top);

        // 2. The tabs, equal widths, 6 DIP apart: Needs you, Claude, Notes, then All, the one that holds the other three's
        //    lines together (the owner: "let's add all tasks here as well"). All is last: the first three are where a line
        //    is sorted to, read left to right by urgency, and All is the sum of them, so it stands at the row's end as a
        //    total does. Then Recent (task 21476d41, InboxRecent), the tasks he added lately, newest first: another way of
        //    looking at the same lines, like All, so it stands beside All at the end. Five cards share the panel's
        //    narrowest width (360 DIP: about 65 DIP a card), so a card's number row shrinks to fit there (TabButton).
        var tabs = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        var order = Enum.GetValues<InboxTab>();
        order.Select((tab, i) => (tab, i)).ToList().ForEach(x =>
        {
            // The Claude card's held counts (task 635f96d2, see TabButton): its lines waiting for the usage limit and those
            // the busy machine holds, then those queued for a free slot (task 0a64f87a), folded subtasks included (task
            // 75f36dbb, ClaudeHeld), none on the other cards.
            var held = x.tab == InboxTab.Claude ? ClaudeHeld(view, inbox) : HeldCounts.None;
            // A card showing held counts is half as wide again as the others, as in the picked mockup, so "0 ⌃6 ▢2" keeps its
            // full size at the usual widths; with nothing held all four share the row equally, as before.
            tabs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(held.Any ? 1.5 : 1, GridUnitType.Star) });
            // The Claude card shows how many of its lines are working, not how many lines it holds (see TabButton).
            // "of N" (task e11a8854): the tab's count with every hiding filter cleared, while one is on.
            var total = view.InboxTotals is { } totals && totals.TryGetValue(x.tab, out var n) ? Maybe<int>.From(n) : Maybe<int>.None;
            var button = TabButton(x.tab, inbox.Count(x.tab), inbox.Tabbed, x.tab == InboxTab.Claude ? Maybe.From(inbox.Working(x.tab)) : Maybe<int>.None, total, held);
            button.Margin = new Thickness(x.i == 0 ? 0 : 3, 0, x.i == order.Length - 1 ? 0 : 3, 0);
            Grid.SetColumn(button, x.i);
            tabs.Children.Add(button);
        });
        header.Children.Add(tabs);

        // 3. This workspace | Everywhere, then Sort (task b6afd4f1, SortButton) and Filter at the right end.
        var scope = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = false };
        var filterText = view.FiltersOn > 0 ? $"Filter · {view.FiltersOn}" : "Filter";
        var filter = InboxButton(Row(InboxMarks.Icon("filter", 14, inboxFilterOpen || view.FiltersOn > 0 ? InboxLook.Ink : InboxLook.Ink2),
                Text(filterText, 12, inboxFilterOpen || view.FiltersOn > 0 ? InboxLook.Ink : InboxLook.Ink2)),
            "Filter", ToggleInboxFilters, new Thickness(8, 4, 8, 4), inboxFilterOpen ? InboxLook.Raised : Brushes.Transparent, 7);
        filter.ToolTip = "Status, Claude, subtasks, grouping by workspace, workspace, assignee and goal filters";
        AutomationProperties.SetItemStatus(filter, inboxFilterOpen ? "expanded" : "collapsed");
        inboxFilterButton = filter;
        DockPanel.SetDock(filter, Dock.Right);
        scope.Children.Add(filter);
        var sort = SortButton(view.Sort);
        DockPanel.SetDock(sort, Dock.Right);
        scope.Children.Add(sort);
        var two = new StackPanel { Orientation = Orientation.Horizontal };
        // NAMED AFTER WHERE YOU ARE (task 6f96cb6e, Petre: "add this group, IAM.GE, and rename This workspace to the name of
        // the workspace. same for the group, name the group"): the first button says the workspace in front ("No
        // workspace" on an unnamed desktop), and a second one, the group of that workspace, shows only while it is in one.
        // Both still follow a desktop switch, so the labels change with it. The group choice on a workspace that stands
        // alone shows that workspace's tasks, so the workspace button is lit then, while the choice waits for the next
        // grouped workspace (TaskWorkspaceFilter.Resolved).
        var groupShown = view.Where.FollowsCurrentGroup && view.HereGroup.HasValue;
        two.Children.Add(Segment(view.HereName, view.Where.FollowsCurrent || (view.Where.FollowsCurrentGroup && !groupShown),
            () => Actions?.FilterWorkspace(TaskWorkspaceFilter.Current),
            $"Only the tasks of {view.HereName}, the workspace you are on, following you when you switch desktops", "This workspace"));
        view.HereGroup.Tap(group => two.Children.Add(Segment(group, groupShown,
            () => Actions?.FilterWorkspace(TaskWorkspaceFilter.CurrentGroup),
            $"The tasks of every workspace in {group}, the group of the workspace you are on, following you when you switch desktops", "This group")));
        two.Children.Add(Segment("Everywhere", view.Where.Any, () => Actions?.FilterWorkspace(TaskWorkspaceFilter.All),
            "The tasks of every workspace"));
        // The workspace switch and, after it, the machine chips share one WrapPanel that fills what Sort and Filter leave
        // (the row's last child, LastChildFill): at the panel's narrow widths the chips wrap under the switch instead of
        // being clipped by the DockPanel (review of task 5602b339: at 360 DIP about 50 DIP were left for two ~80 DIP chips).
        var left = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new Border
        {
            Background = InboxLook.Surface, BorderBrush = InboxLook.Hairline, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9), Padding = new Thickness(2), Child = two,
        });
        // THE MACHINE CHIPS (Deskbar task 5602b339; Petre: "i also want to know in the chips at the top of the list, in
        // inbox, tasks running on different boxes", and he picked option B of
        // https://claude.ai/artifact/1XjhT92txtWb32pmSBy4y9, in this row): this PC and each paired server, outlined like a
        // line's server chip, with how many tasks run there under the other filters. A click lists only that machine's
        // tasks (TasksBoard.FilterMachine) on the All tab, where the count holds, and again lists every task; the one in
        // force is filled. None while no server is paired, so the row stays as it was.
        view.Machines.ToList().ForEach(m => left.Children.Add(MachineChipButton(m)));
        // THE HOSTED FILTER'S CHIP (task 9f4dc9a5, TasksWindow.Hosted.cs): on a PC that runs sessions for another PC, one
        // more chip after the machine chips lists only those sessions. None on a PC that hosts nothing.
        if (view.Hosted is { Lines.Count: > 0 } hosted) left.Children.Add(HostedChipButton(hosted, HostedOnlyNow(view)));
        scope.LastChildFill = true;
        scope.Children.Add(left);
        header.Children.Add(scope);
        // Who the tasks are with, under it; no row while no task is with anyone (PeopleRow).
        if (view.People.Count > 0) header.Children.Add(PeopleRow(view.People));

        // 4. WHAT HIDES TASKS, while the sheet is folded (task e11a8854, InboxTabs.Hiding has the why): "Only" and a chip per
        //    hiding filter, each with its own × that turns that filter off, then how many lines they hide. Unfolded, the
        //    sheet shows the same filters lit, so the row would only repeat it.
        if (!inboxFilterOpen && view.HidingFilters.Count > 0) header.Children.Add(HidingRow(view, inbox));

        // The sheet: today's chip rows, unfolded under the header until Filter folds it again.
        (inboxSheet.Parent as Panel)?.Children.Remove(inboxSheet);
        inboxSheet.Visibility = inboxFilterOpen ? Visibility.Visible : Visibility.Collapsed;
        header.Children.Add(inboxSheet);

        return new Border
        {
            Padding = new Thickness(12, 12, 12, 10),
            BorderBrush = InboxLook.Hairline,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = header,
        };
    }

    // A tab: its mark and count over its name. The chosen one is lighter, edged, with a 3 DIP bar along its bottom.
    //
    // THE CLAUDE CARD COUNTS THE LINES THAT ARE WORKING, NOT ALL ITS LINES. Its history, because each step had a reason:
    //   1. It showed its line count, like the other cards. But the tab also holds idle tasks, ones stopped on the usage
    //      limit and ones whose resume waits behind the cap on running sessions (task f9b7a6cc, an owner: "i have a limit of
    //      10 parallel sessions in deskbar but there are 14 items in claude, why?"), so 14 lines read as 14 running
    //      sessions past a cap of 10.
    //   2. For that, it showed what the cap counts, "8/10": running sessions over the cap (ClaudeSessions.Slots). That
    //      went wrong the other way. The cap is worked out again on every poll from the usage pace, so the small number
    //      kept moving, and the big number follows the cap's own rules (ClaudeRunning leaves out a session that waits on a
    //      background job and counts sessions that are not tasks) rather than the marks of the lines, so it could
    //      disagree with the tab: "2/1" over a list with four lines spinning under "Working now".
    //   3. Now it shows how many lines of its tab carry the working mark (InboxView.Working), the ones whose icon spins,
    //      under the same scope and filters as the list: "if 2 sessions are working the number is 2, if 5 then 5". The
    //      cap is not on the card. It stays on the bar's footer (FloatingBar.InboxFooter, PaintSessionCap), where it is
    //      also set. A task with two working sessions is one line and counts once. The tooltip gives the line count too.
    //      Sessions started anyway past the usage pace (task 3206e543) are counted apart on that footer only ("8/6 +6
    //      anyway"); the card does not know them.
    // The number is not a line count, so this card never says "of N" (below).
    //   4. HELD COUNTS AFTER THE NUMBER (task 635f96d2, Petre with a screenshot of the card reading 0 over six tasks under
    //      Usage limit: "show held tasks on the chip", then "held tasks should be differentiated for why they're being
    //      hold - ai limit vs computer resources"; he picked A of https://claude.ai/artifact/SWinDJCFWKNyuA1dSb7Zd8). The
    //      big number stays what step 3 made it. After it, small, come the lines held back: the usage limit's ceiling in
    //      its red with how many wait for the usage, then the machine's chip in teal with how many the busy machine holds
    //      (InboxView.Marked over the same lines, so each count is what that section of the list holds, plus the held
    //      subtasks folded under their parents with no line of their own, task 75f36dbb, which the tooltip names; without
    //      them a busy machine that held only folded subtasks showed no chip at all). A count of 0 is not
    //      drawn, so an ordinary card looks as it did. The cap on running sessions is not a hold here: "Waiting for a slot"
    //      runs as soon as a slot frees and keeps its own section, uncounted on the card.
    //
    // "OF N" (task e11a8854): while a filter hides tasks, a card whose count it shrinks says what it would count with every
    // hiding filter cleared, small and quiet after the number: "40 of 112". So a drop in a count says it is a filter's
    // doing, with the filter's chip right under the header. Not on the Claude card: its number is not a line count.
    Button TabButton(InboxTab tab, int count, bool tabbed, Maybe<int> working = default, Maybe<int> total = default, HeldCounts? held = null)
    {
        var chosen = tab == inboxTab && tabbed;
        var (name, mark, ink) = TabFace(tab);
        var holds = held ?? HeldCounts.None;
        var numbers = Row(InboxMarks.Icon(mark, 18, ink, chosen ? InboxLook.Raised : InboxLook.Surface),
            Text(working.HasValue ? $"{working.Value}" : $"{count}", 19, InboxLook.Ink, FontWeights.SemiBold));
        // Step 4 above: each hold with lines in it, its mark and its count in the mark's colour, the limit first, then the
        // machine, then the queue (task 0a64f87a, the owner's pick A of the "queued tasks on the Claude card" mockup): the
        // lines waiting only for a free slot, last because they go first, by themselves, once one frees.
        // Then the tasks Petre held by hand (task 5e98db4d, the owner's pick A of the "held by you" mockup), last because
        // they are the only ones that never go by themselves.
        new[] { (Count: holds.Limit, Mark: InboxMark.UsageLimit), (Count: holds.Machine, Mark: InboxMark.MachineBusy),
                (Count: holds.Queued, Mark: InboxMark.WaitsForSlot), (Count: holds.Held, Mark: InboxMark.HeldByYou) }
            .Where(h => h.Count > 0).ToList()
            .ForEach(h => numbers.Children.Add(HeldCount(h.Mark, h.Count, HeldOf(h.Mark))));
        // Only when the filters really take lines from this card: an equal total says nothing, and a smaller one (the task
        // kept on show past the Claude switch while it is selected) would read as nonsense.
        var hidden = working.HasNoValue && total.HasValue && total.Value > count;
        if (hidden)
        {
            var of = Text($"of {total.Value}", 11, InboxLook.Ink2, FontWeights.Normal, new Thickness(4, 0, 0, 2));
            of.VerticalAlignment = VerticalAlignment.Bottom;
            numbers.Children.Add(of);
        }
        var content = new StackPanel();
        // A horizontal row neither wraps nor trims, so at the narrowest panel a card with "of 112" (task e11a8854) was
        // wider than its face. Its row therefore shrinks to fit when, and only when, it does not: a Viewbox that scales
        // down, never up, so at every usual width it is drawn exactly as before. Since the fifth card (Recent, task
        // 21476d41) every card's row goes in one: at 360 DIP a card is about 50 DIP inside, and a mark beside a
        // three-digit count is wider than that.
        content.Children.Add(new Viewbox { Child = numbers, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left });
        var caption = Text(name, 12, chosen ? InboxLook.Ink : InboxLook.Ink2, chosen ? FontWeights.SemiBold : FontWeights.Normal, new Thickness(0, 3, 0, 0));
        // Five cards share the row now, so at the narrowest panel a long name ends in "…" rather than spilling out of its card.
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        content.Children.Add(caption);
        var face = new Grid();
        face.Children.Add(new Border
        {
            Background = chosen ? InboxLook.Raised : InboxLook.Surface,
            BorderBrush = chosen ? InboxLook.Ink3 : InboxLook.Hairline,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(10, 8, 10, 10),
            Child = content,
        });
        if (chosen)
            face.Children.Add(new Border
            {
                Height = 3, Background = InboxLook.Ink, CornerRadius = new CornerRadius(3, 3, 0, 0),
                VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(10, 0, 10, 0),
            });
        var button = Flat(face, name, () => ChooseInboxTab(tab), new Thickness(0));
        // The three share the row in equal parts, so the face fills its button: the toolbar's FlatButton centres its content.
        button.Template = StretchedFace;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        // Dimmed while the tabs do not apply (a search, Closed or Snoozed): the list is the matches, whatever tab is chosen.
        button.Opacity = tabbed ? 1 : 0.45;
        button.ToolTip = working.HasValue
            ? $"{name}: {count}. " + string.Join(", ", new[]
                {
                    $"{working.Value} working now",
                    // The usage alarm's holds apart from the limit's (task 45dfd9b3): the red count is both, and "3 wait
                    // for the usage limit" at 56% of the window read as a wrong sum when the alarm held all three.
                    holds.Limit - holds.Alarm > 0 ? $"{holds.Limit - holds.Alarm} {Wait(holds.Limit - holds.Alarm)} for the usage limit" : "",
                    holds.Alarm > 0 ? $"{holds.Alarm} held by the usage alarm (it holds only Deskbar's own starts, see deskbar.cmd usage-hold)" : "",
                    holds.Machine > 0 ? $"{holds.Machine} {Wait(holds.Machine)} for the machine" : "",
                    holds.Queued > 0 ? $"{holds.Queued} {Wait(holds.Queued)} for a free slot" : "",
                    holds.Held > 0 ? $"{holds.Held} held by you" : "",
                    // Task 75f36dbb: so a count larger than the lines in the held sections says why.
                    holds.Folded > 0 ? $"{holds.Folded} of the waiting {(holds.Folded == 1 ? "is a subtask" : "are subtasks")} folded under {(holds.Folded == 1 ? "its parent" : "their parents")}" : "",
                }.Where(part => part.Length > 0)) + HeldNames()
            : hidden ? $"{name}: {count} of {total.Value}. The filters under the header hide the other {total.Value - count}"
            : $"{name}: {count}";
        AutomationProperties.SetItemStatus(button, chosen ? "selected" : "");
        return button;
    }

    /// <summary>The marks of the Claude card's held counts, in the card's order: the limit, the machine, the queue, held by you.</summary>
    internal static readonly IReadOnlyList<InboxMark> HeldMarks = [InboxMark.UsageLimit, InboxMark.MachineBusy, InboxMark.WaitsForSlot, InboxMark.HeldByYou];

    // How many held titles the card's tooltip names under one hold before it says "and N more".
    const int HeldNamesShown = 5;

    // The held tasks of one hold, as the view last drawn found them (TasksView.HeldTasks, task 55a33d1d).
    IReadOnlyList<HeldTask> HeldOf(InboxMark mark) =>
        (latest?.HeldTasks ?? []).Where(t => t.Mark == mark).ToArray();

    // THE CARD'S TOOLTIP NAMES THE HELD TASKS (Deskbar task 55a33d1d, Petre: "i can't see what task that hand is for"). Its
    // counts are over every tab and the folded subtasks, so the task behind a hand or a clock is often on no line of the
    // Claude tab, and a count alone left him hunting for it. Under the counts in words, one block per hold: its name, then
    // each task's title, at most HeldNamesShown of them. Empty while nothing is held.
    string HeldNames() =>
        string.Concat(HeldMarks.Select(mark => HeldOf(mark) switch
        {
            { Count: 0 } => "",
            var held => $"\n\n{InboxMarks.WordsOf(mark)}:" + string.Concat(held.Take(HeldNamesShown).Select(t => $"\n  {t.Title}"))
                + (held.Count > HeldNamesShown ? $"\n  and {held.Count - HeldNamesShown} more" : ""),
        }));

    // One held count on the Claude card (step 4 of TabButton's comment): the hold's mark at 13 DIP and the count beside it,
    // both in the mark's colour, 3 DIP apart, a little after what comes before it (the mockup's .held).
    // A CLICK ON IT OPENS ITS TASK (Deskbar task 55a33d1d): the count is a small flat button inside the card's, which marks
    // its click handled so the card's own click (choosing the Claude tab) does not follow. One task: that task. Several: the
    // one after the task picked now, round to the first, so clicks walk through them. ShowTask lets the task past every
    // filter and unfolds a folded subtask, so it is on show whatever tab or filter it hides behind. Its tooltip names the
    // tasks a click goes through. With no tasks known (the view did not list them) it stays the plain mark and count.
    FrameworkElement HeldCount(InboxMark mark, int count, IReadOnlyList<HeldTask> tasks)
    {
        var held = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        held.Children.Add(InboxMarks.Icon(InboxMarks.IconOf(mark), 13, InboxMarks.InkOf(mark)));
        held.Children.Add(Text($"{count}", 13, InboxMarks.InkOf(mark), FontWeights.SemiBold, new Thickness(3, 0, 0, 0)));
        if (tasks.Count == 0 || Actions?.ShowTask is not { } show)
        {
            held.Margin = new Thickness(6, 0, 0, 0);
            return held;
        }
        var button = Flat(held, $"{InboxMarks.WordsOf(mark)}: open its task", () =>
        {
            var picked = tasks.Select(t => t.Id).ToList().IndexOf(selectedId.GetValueOrDefault(Guid.Empty));
            show(tasks[(picked + 1) % tasks.Count].Id);
        }, new Thickness(2, 0, 2, 0));
        button.Background = Brushes.Transparent;
        button.Margin = new Thickness(4, 0, 0, 0);
        button.ToolTip = $"{InboxMarks.WordsOf(mark)}, click to open " + (tasks.Count == 1 ? "it" : "the next one") + ":"
            + string.Concat(tasks.Take(HeldNamesShown).Select(t => $"\n  {t.Title}"))
            + (tasks.Count > HeldNamesShown ? $"\n  and {tasks.Count - HeldNamesShown} more" : "");
        return button;
    }

    static string Wait(int count) => count == 1 ? "waits" : "wait";

    /// <summary>The Claude card's held counts (task 635f96d2): lines waiting for the usage limit, lines the busy machine holds, lines queued for a free slot (task 0a64f87a), and tasks Petre held by hand (task 5e98db4d).</summary>
    internal sealed record HeldCounts(int Limit, int Machine, int Queued = 0, int Held = 0)
    {
        internal static readonly HeldCounts None = new(0, 0);
        internal bool Any => Limit > 0 || Machine > 0 || Queued > 0 || Held > 0;

        /// <summary>How many of <see cref="Limit"/> the usage alarm holds rather than the limit (task 45dfd9b3, TasksView.AlarmHeld).</summary>
        internal int Alarm { get; init; }

        /// <summary>How many of the three counts are subtasks with no line of their own (task 75f36dbb, TasksView.FoldedHeld).</summary>
        internal int Folded { get; private init; }

        /// <summary>These counts with the held subtasks that have no line added, and remembered as folded.</summary>
        internal HeldCounts WithFolded(HeldCounts folded) =>
            new(Limit + folded.Limit, Machine + folded.Machine, Queued + folded.Queued, Held + folded.Held)
            {
                Alarm = Alarm + folded.Alarm,
                Folded = Folded + folded.Limit + folded.Machine + folded.Queued + folded.Held,
            };
    }

    // The Claude card's held counts (step 4 of TabButton's comment): the lines wearing the usage limit's or the machine's
    // mark, plus the held subtasks folded away with no line (task 75f36dbb, TasksBoard.WithInbox has the why). Without
    // those a busy machine holding only folded subtasks showed no chip at all. Counted over every tab (InboxTab.All), not
    // only Claude's (task 75f36dbb too): a held subtask drawn under its parent's line sits in the parent's tab, Notes or
    // Needs you, and is held all the same. The queue (task 0a64f87a) and the holds by hand (task 5e98db4d, report #81: eleven
    // held tasks were on no card) are counted the same way.
    static HeldCounts ClaudeHeld(TasksView view, InboxView inbox) =>
        new HeldCounts(inbox.Marked(InboxTab.All, InboxMark.UsageLimit), inbox.Marked(InboxTab.All, InboxMark.MachineBusy),
                inbox.Marked(InboxTab.All, InboxMark.WaitsForSlot), inbox.Marked(InboxTab.All, InboxMark.HeldByYou)) { Alarm = view.AlarmHeld }
            .WithFolded(view.FoldedHeld);

    /// <summary>For the tests: the Claude card's held counts as last drawn, null while the Inbox is not on show.</summary>
    internal HeldCounts? ClaudeHeldShown => latest is { Inbox: { } inbox } shown ? ClaudeHeld(shown, inbox) : null;
    // A tab card's name, its mark (an InboxMarks icon) and the mark's colour. Each of the first three wears the mark of what
    // it mostly holds, in that state's colour. All holds every state, so it wears none of theirs: a plain stack of cards
    // (InboxMarks' "all") in the quiet ink Notes uses, so it reads as the total and does not compete with Needs you's amber.
    static (string Name, string Mark, Brush Ink) TabFace(InboxTab tab) => tab switch
    {
        InboxTab.NeedsYou => ("Needs you", "ask", InboxLook.Amber),
        InboxTab.Claude => ("Claude", "working", InboxLook.Blue),
        InboxTab.Notes => ("Notes", "note", InboxLook.Ink2),
        // Recent (task 21476d41) holds every state too, so like All it wears a mark of its own, a clock, in the quiet ink.
        InboxTab.Recent => ("Recent", "recent", InboxLook.Ink2),
        _ => ("All", "all", InboxLook.Ink2),
    };

    // A button that is only its content, stretched across it: the tabs' template. Made once per window, since a template
    // belongs to the thread that made it and the tests build windows on several threads.
    ControlTemplate StretchedFace => stretchedFace ??= MakeStretchedFace();
    ControlTemplate? stretchedFace;

    static ControlTemplate MakeStretchedFace()
    {
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Stretch);
        return new ControlTemplate(typeof(Button)) { VisualTree = presenter };
    }

    // `label` is what the button says, `name` what a screen reader and the tests call it. They differ on the scope buttons
    // named after a workspace or group (task 6f96cb6e): the name stays "This workspace" or "This group" whatever the label.
    // A long workspace name is cut with an ellipsis at 90 DIP, so the three buttons and Filter fit a panel of usual width
    // (at the narrowest, 360 DIP, two long names can still push Everywhere past the edge); the tooltip has the whole name.
    Button Segment(string label, bool on, Action press, string tip, string? name = null)
    {
        var text = Text(label, 12, on ? InboxLook.Ink : InboxLook.Ink2, on ? FontWeights.SemiBold : FontWeights.Normal);
        text.MaxWidth = 90;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        var button = InboxButton(text, name ?? label, press,
            new Thickness(10, 3, 10, 3), on ? InboxLook.Raised : Brushes.Transparent, 7, on ? InboxLook.StrongLine : null);
        button.ToolTip = tip;
        AutomationProperties.SetItemStatus(button, on ? "checked" : "unchecked");
        return button;
    }

    void ToggleInboxFilters()
    {
        inboxFilterOpen = !inboxFilterOpen;
        RedrawInbox();
    }

    // The Filter button the header shows now (the header is rebuilt with the view; the newest one is on screen).
    Button? inboxFilterButton;

    // A press outside the unfolded sheet folds it (wired in the constructor, ahead of the click it belongs to, which still
    // goes through: the sheet is a panel of chips, not a dialog that eats the click). Not a press on the sheet itself, and
    // not on the Filter button: its own click toggles the sheet, and folding it here first would make that click open it
    // again. Inside or outside is read from where the press landed (the route up from its source), because IsMouseOver is
    // false for a press the tests raise. The menus of the sheet's dropdowns are popups, and a pick in one must not fold it:
    // the route from a menu item has to end in the sheet (see PressIsIn). The redraw this asks for is held by Present
    // while the button is down (MustWait), so the control under the press is still there for its click; the release draws
    // it (the window's MouseLeftButtonUp). Left button only: a right-click's menu opens on its release, from the line it
    // went down on, and a redraw between would replace that line.
    void FoldInboxFilterOnPressOutside(MouseButtonEventArgs e)
    {
        if (!inboxFilterOpen || e.ChangedButton != MouseButton.Left) return;
        if (PressIsIn(e.OriginalSource, inboxSheet) || PressIsIn(e.OriginalSource, inboxFilterButton)) return;
        inboxFilterOpen = false;
        RedrawInbox();
    }

    // Whether the element a press landed on is the container or inside it: up the visual tree, and up the logical one where
    // that ends (a text run is no visual, a popup's root has no visual parent but is tied to its owner).
    static bool PressIsIn(object? source, DependencyObject? container)
    {
        for (var node = source as DependencyObject; node is not null;
            node = (node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : null) ?? LogicalTreeHelper.GetParent(node))
            if (ReferenceEquals(node, container)) return true;
        return false;
    }

    // Ctrl+F (FocusSearch): on a task's or the manager's page the row is hidden while empty (PaintSearchRow), so it is
    // shown first, or the keyboard would go to a box nobody can see. On the Inbox's list it is already there.
    void ShowInboxSearch()
    {
        // Asked for on a page even while the box has text, so an Esc that empties it there leaves the row in sight.
        if (latest?.Inbox is null || inboxSearchOpen || !OnInboxPage) return;
        inboxSearchOpen = true;
        // Drawn again, so the signature knows the row is asked for; the row painted at once too, in case a redraw is
        // held. Only the row: PaintInboxChrome would also bring back the header and foot the page has just hidden.
        RedrawInbox();
        PaintSearchRow(true);
        UpdateLayout();
    }

    // --- the footer ----------------------------------------------------------------------------------------------------

    // The view switch, Inbox, List, Matrix (from 780 DIP, as the toolbar's), Stats, and the Manager button at the right end.
    // The panel's foot in every view (PaintInboxChrome), the view on show on its pill: the same buttons calling the same
    // actions wherever it is drawn, so a click on List from the Inbox's foot and from the List's own foot are one thing.
    UIElement InboxFooterOf(TasksView view)
    {
        var dock = new DockPanel { LastChildFill = false };
        var manager = InboxButton(Row(InboxMarks.Icon("spark", 13, InboxLook.Violet), Text("Manager", 12, InboxLook.Ink2)),
            "Manager", () => Actions?.OpenManager?.Invoke(), new Thickness(7, 4, 7, 4), Brushes.Transparent, 7);
        manager.ToolTip = "Open the manager session";
        DockPanel.SetDock(manager, Dock.Right);
        dock.Children.Add(manager);
        // The keys card's quiet entry (task b61f79de), so the card is found without knowing ? or F1.
        var keys = KeysHint();
        DockPanel.SetDock(keys, Dock.Right);
        dock.Children.Add(keys);
        // Which view is on show: Stats lies over the others, the Inbox is drawn only while chosen, the Matrix only while
        // the switch says so and the panel is wide enough (view.Matrix is already both).
        var shown = view.Stats is not null ? "Stats" : view.Inbox is not null ? "Inbox" : view.Matrix ? "Matrix" : "List";
        var views = new StackPanel { Orientation = Orientation.Horizontal };
        var inbox = ViewButton("inbox", "Inbox", shown == "Inbox", () => Actions?.ShowInbox?.Invoke(true));
        // The toolbar's Inbox chip used to carry this; the foot is now the Inbox's one entry, so it says what it opens.
        inbox.ToolTip = "The tasks in tabs: what needs you, what Claude has, your notes, all of them, and the ones you added lately";
        views.Children.Add(inbox);
        views.Children.Add(ViewButton("list", "List", shown == "List", () => Actions?.ShowMatrix(false)));
        if (view.MatrixAllowed) views.Children.Add(ViewButton("grid", "Matrix", shown == "Matrix", () => Actions?.ShowMatrix(true)));
        if (Actions?.ShowStats is { } stats) views.Children.Add(ViewButton("stats", "Stats", shown == "Stats", stats));
        DockPanel.SetDock(views, Dock.Left);
        dock.Children.Add(views);
        return new Border
        {
            Padding = new Thickness(10, 6, 10, 6),
            BorderBrush = InboxLook.Hairline,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = dock,
        };
    }

    Button ViewButton(string icon, string name, bool on, Action press)
    {
        var button = InboxButton(Row(InboxMarks.Icon(icon, 13, on ? InboxLook.Ink : InboxLook.Ink2),
                Text(name, 12, on ? InboxLook.Ink : InboxLook.Ink2, on ? FontWeights.SemiBold : FontWeights.Normal)),
            name, press, new Thickness(7, 4, 7, 4), on ? InboxLook.Raised : Brushes.Transparent, 7);
        button.Margin = new Thickness(0, 0, 2, 0);
        AutomationProperties.SetItemStatus(button, on ? "checked" : "unchecked");
        return button;
    }

    // --- small parts ---------------------------------------------------------------------------------------------------

    // A section's caption: the words in capitals, how many lines it has, and the plain words after it (spec, "The three
    // tabs"). The idle part of the Claude tab sits under a dashed line, as the List's idle divider does.
    //
    // UNDER A WORKSPACE (task f99d70e7, underWorkspace): when the lines are grouped workspace first, the section divides a
    // workspace's block rather than the tab, so it is indented to sit under the workspace's name, a size smaller, and
    // without the plain words: "a pull request waits for you" repeated in every workspace would only add noise, and the
    // top-level caption of an ungrouped list still carries them.
    static UIElement SectionCaption(InboxSection section, int count, bool afterAnother, bool underWorkspace = false)
    {
        var (caption, words) = InboxTabs.CaptionOf(section);
        var left = underWorkspace ? 24 : 10;
        // Tighter since task 74062a9a ("make it a bit more compact", pick B of docs/superpowers/mockups/
        // 2026-12-13-compact-task-list.html): a caption sits closer to the lines it heads. It was 8/6 above and 4 below under a
        // workspace, 13/10 above and 5 below at the top level.
        var top = underWorkspace ? (afterAnother ? 6 : 4) : (afterAnother ? 8 : 6);
        var bottom = underWorkspace ? 2 : 3;
        var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(left, top, 10, bottom), Tag = "task-group" };
        // Found by its section when a kind button on the bar opens the panel there (ShowInboxSection, task a0dabf4c).
        // Grouped, several workspaces carry the same id, and the first one drawn is where the panel scrolls to.
        AutomationProperties.SetAutomationId(line, SectionId(section));
        var size = underWorkspace ? 10.5 : 11;
        line.Children.Add(Text(caption.ToUpperInvariant(), size, InboxLook.Ink3, FontWeights.SemiBold));
        line.Children.Add(Text($"{count}", size, InboxLook.Ink2, FontWeights.SemiBold, new Thickness(underWorkspace ? 5 : 7, 0, 0, 0)));
        if (words.Length > 0 && !underWorkspace) line.Children.Add(Text(words, 12, InboxLook.Ink3, FontWeights.Normal, new Thickness(7, 0, 0, 0)));
        if (section != InboxSection.Idle) return line;
        var dashed = new StackPanel { Tag = "task-group" };
        // The outer element is the one in Rows, so it carries the id the kind buttons look for (ShowInboxSection).
        AutomationProperties.SetAutomationId(dashed, SectionId(section));
        AutomationProperties.SetAutomationId(line, "");
        dashed.Children.Add(new System.Windows.Shapes.Rectangle
        {
            Height = 1, Stroke = InboxLook.StrongLine, StrokeThickness = 1, StrokeDashArray = [3, 3], SnapsToDevicePixels = true,
            Margin = new Thickness(left, 6, 10, 0),
        });
        line.Margin = new Thickness(left, 4, 10, bottom);
        dashed.Children.Add(line);
        return dashed;
    }

    // "Showing the latest 200 of 230 closed": tagged as a caption, so the keys and clicks that skip captions skip it.
    static UIElement ClosedNoteLine(string note)
    {
        var line = Text($"Showing {note}", 12, InboxLook.Ink3, FontWeights.Normal, new Thickness(10, 6, 10, 3));
        line.Tag = "task-group";
        AutomationProperties.SetAutomationId(line, "task-closed-note");
        return line;
    }

    // The caption of a section that folds by itself, With others (Deskbar task f61c239a; InboxWorkspaceGroups.WithOthersKey
    // has the why): the plain caption's words behind a chevron, in a button that folds the section's lines away in every
    // tab. The count stays while folded, so a colleague's new question still shows in it. The same parts as
    // WorkspaceCaption, whose comments say why each is there: folds on the press, the LinkButton template, stretched,
    // tagged as a caption, "expanded" or "collapsed" as its item status.
    UIElement FoldingSectionCaption(InboxSectionCount section, Guid key, bool folded, bool afterAnother)
    {
        var name = InboxTabs.CaptionOf(section.Section).Caption;
        var words = (FrameworkElement)SectionCaption(section.Section, section.Count, afterAnother);
        // The plain caption's space above and below moves to the row around the button, less the button's own 2 DIP padding,
        // so folding or not the caption stands where it did. So does its id (ShowInboxSection looks among Rows' children).
        var space = words.Margin;
        words.Margin = new Thickness(0);
        words.Tag = null;
        AutomationProperties.SetAutomationId(words, "");
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(new Border { Child = InboxMarks.Icon(folded ? "chevR" : "chevD", 10, InboxLook.Ink3), Width = 14, VerticalAlignment = VerticalAlignment.Center });
        line.Children.Add(words);
        // FoldProject and not the action itself: while the open page of one of the section's tasks holds the fold open for
        // the draw (FoldedNow), a click means leaving that page, as on a project's head.
        var button = InboxButton(line, name, () => FoldProject(key, folded), new Thickness(0, 2, 6, 2), Brushes.Transparent, 5);
        PressToFold(button);
        button.Template = (ControlTemplate)FindResource("LinkButton");
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Tag = "task-group";
        button.ToolTip = folded ? $"Show the {section.Count} under {name}" : $"Fold {name} away, in every tab";
        AutomationProperties.SetItemStatus(button, folded ? "collapsed" : "expanded");
        var caption = new Border { Margin = new Thickness(4, space.Top - 2, 10, space.Bottom - 2), Child = button, Tag = "task-group" };
        AutomationProperties.SetAutomationId(caption, SectionId(section.Section));
        return caption;
    }

    // A workspace's caption over its block (task 5fbb78ea, made the top level by task f99d70e7): a chevron, the workspace's
    // dot in its colour, its name and how many lines the block holds, as the line's chip names it, so the caption and the
    // chips below read as one thing. It heads the block, so it is now the larger caption, in a title's ink, with a hairline
    // above that parts it from the workspace before. Tagged as a caption, so the keys and clicks that skip captions skip it.
    //
    // A CLICK FOLDS IT (task 3bec9b6d, "ability to collapse workspaces"): the caption is a button, the chevron says which way
    // it stands (down: its lines show; right: folded), and a click hides or shows the workspace's lines in every tab at
    // once (TasksBoard.FoldWorkspace). The count stays the block's full count while folded, and the caption then also says
    // what is behind it, section by section ("Questions 2, To merge 1", from task f99d70e7's mockup), so a busy workspace
    // can be folded without losing sight of a question in it. Named after the workspace, with "expanded" or "collapsed" as
    // its item status, the way the Filter button reports its sheet.
    // `folding` runs just before a click folds or unfolds, for the sticky copy of the caption (TasksWindow.StickyCaption.cs).
    UIElement WorkspaceCaption(TasksView view, InboxWorkspaceRun run, bool folded, bool afterAnother, Action? folding = null)
    {
        var place = run.Workspace.Bind(id => view.Places.TryFirst(p => !p.IsGroup && p.Workspace == id));
        var name = place.Map(p => p.Name).GetValueOrDefault("No workspace");
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        // The chevron sits in the room the caption's left margin had, so the dot lines up with the lines' marks below.
        head.Children.Add(new Border { Child = InboxMarks.Icon(folded ? "chevR" : "chevD", 10, InboxLook.Ink3), Width = 14, VerticalAlignment = VerticalAlignment.Center });
        if (place.HasValue)
            head.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 8, Height = 8, Fill = place.Value.Colour ?? InboxLook.Ink3, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center,
            });
        head.Children.Add(Text(name, 13.5, InboxLook.Ink, FontWeights.SemiBold));
        head.Children.Add(Text($"{run.Count}", 12.5, InboxLook.Ink3, FontWeights.Normal, new Thickness(7, 0, 0, 0)));
        var line = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(head, Dock.Left);
        line.Children.Add(head);
        // A folded workspace's summary after the count, cut with an ellipsis on a narrow panel (its tooltip has it whole).
        if (folded && run.Sections.Count > 0)
            line.Children.Add(new TextBlock
            {
                Text = FoldedSummary(run), FontSize = 11.5, Foreground = InboxLook.Ink3, Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            });
        var key = InboxWorkspaceGroups.FoldKey(run.Workspace);
        var button = InboxButton(line, name, () =>
        {
            folding?.Invoke();
            Actions?.FoldWorkspace?.Invoke(key, !folded);
        }, new Thickness(0, 2, 6, 2), Brushes.Transparent, 5);
        // Folds on the press, not the release (TasksWindow.PressFold.cs, task 9e256388).
        PressToFold(button);
        // AT THE LEFT EDGE (task 86b4716c, "align groups to the left"): Flat's FlatButton template centres its content and
        // ignores HorizontalContentAlignment, so each caption sat in the middle of the panel by its own width, a folded one
        // with a long summary further left than a short one. LinkButton is that template with the content stretched, as the
        // page's parent band and subtask links use; its hover fills the button's background, transparent here, so the
        // whole caption row lights up under the mouse, which says it is a button.
        button.Template = (ControlTemplate)FindResource("LinkButton");
        // Stretched to the panel's width, so the summary has a width to be cut against; the content stays at the left.
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Tag = "task-group";
        button.ToolTip = folded ? $"Show {name}'s lines: {FoldedSummary(run)}" : $"Fold {name}'s lines away, in every tab";
        AutomationProperties.SetItemStatus(button, folded ? "collapsed" : "expanded");
        // The hairline above parts this workspace from what is drawn before it; the first caption in the list has none.
        return new Border
        {
            BorderBrush = InboxLook.Hairline, BorderThickness = new Thickness(0, afterAnother ? 1 : 0, 0, 0),
            // Tighter since task 74062a9a (was 10 above the hairline and 8 below it).
            Margin = new Thickness(4, afterAnother ? 6 : 4, 10, 0), Padding = new Thickness(0, afterAnother ? 5 : 0, 0, 0),
            Child = button, Tag = "task-group",
        };
    }

    // What a folded workspace's caption says is behind it: each section's caption and count, in the sections' order,
    // "Questions 2, To merge 1".
    internal static string FoldedSummary(InboxWorkspaceRun run) =>
        string.Join(", ", run.Sections.Select(s => $"{InboxTabs.CaptionOf(s.Section).Caption} {s.Count}"));

    // THE WORKSPACES FOLDED FOR THIS DRAW (task 3bec9b6d): the saved ones, less any whose line the panel is about to point
    // at. A task just added (the glow) or the task whose page is open must not be hidden behind a fold, so its workspace
    // is unfolded, for good, as a click on its caption would. The save runs after this draw (BeginInvoke), since it
    // redraws the panel, and a redraw inside a draw doubles rows.
    // NOT a terminal brought to the front (inboxRevealPending): alt-tabbing to a folded workspace's terminal is an
    // everyday thing, and each one would undo the fold (review finding). The selection and the tab still follow it; the
    // folded caption says where its line is.
    IReadOnlySet<Guid> FoldedNow(TasksView view)
    {
        var (folded, unfold) = FoldedFor(view);
        // A project (Core's InboxProjects) is opened for the draw only, not saved open, when the line it hides is the open
        // page's: opening a task from its do-next list shows the task's line while its page is open, and the project folds
        // again once the page closes, so the Inbox stays one line per project. A task just added (the glow) opens its
        // project for good (review finding: the glow is cleared after one draw, and the new line would fold away under the
        // selection on the next pulse). A workspace or bar group is unfolded for good, as before. With others (Deskbar task
        // f61c239a) only ever opens for the draw, for the glow too: he folds it to keep it out of the way, and neither opening
        // one of its tasks from the bar nor adding a subtask on that task's page may undo that (review finding).
        var groupOf = GroupOfFor(view);
        var glowKeys = view.Inbox is { } inbox && inboxGlowPending is Guid glowing
            ? inbox.Lines.Where(l => l.Id == glowing).SelectMany(l => InboxWorkspaceGroups.FoldsHiding(l, view.FoldedWorkspaces, groupOf)).ToHashSet()
            : [];
        var saved = unfold.Where(key => key != InboxWorkspaceGroups.WithOthersKey && (!view.Projects.Any(p => p.Project == key) || glowKeys.Contains(key))).ToArray();
        if (saved.Length > 0 && Actions?.FoldWorkspace is { } fold) Dispatcher.BeginInvoke(() => saved.ToList().ForEach(key => fold(key, false)));
        return folded;
    }

    // What FoldedNow draws with, and the workspaces it unfolds, without unfolding anything: InboxSignature reads it too, so
    // a glow set after the line's first draw (TasksBoard.ShowAdded refreshes, then glows) changes the signature and the
    // redraw it asks for is not skipped as already drawn (review finding). Every line of the Inbox, not only the tab's,
    // so the two agree.
    (IReadOnlySet<Guid> Folded, IReadOnlyList<Guid> Unfold) FoldedFor(TasksView view)
    {
        if (view.FoldedWorkspaces.Count == 0 || view.Inbox is not { } inbox) return (view.FoldedWorkspaces, []);
        var wanted = new[] { inboxGlowPending, inboxPage }.OfType<Guid>().ToHashSet();
        // A folded group hides the line as its workspace's fold does (task 0392de7b): both keys are let go.
        var groupOf = GroupOfFor(view);
        var unfold = inbox.Lines.Where(l => wanted.Contains(l.Id))
            .SelectMany(l => InboxWorkspaceGroups.FoldsHiding(l, view.FoldedWorkspaces, groupOf)).Distinct().ToArray();
        return unfold.Length == 0 ? (view.FoldedWorkspaces, []) : (view.FoldedWorkspaces.Except(unfold).ToHashSet(), unfold);
    }

    static TextBlock Text(string text, double size, Brush ink, FontWeight? weight = null, Thickness? margin = null) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = ink,
        FontWeight = weight ?? FontWeights.Normal,
        Margin = margin ?? new Thickness(0),
        VerticalAlignment = VerticalAlignment.Center,
    };

    // Parts side by side, 6 DIP apart, centred on one line.
    static StackPanel Row(params UIElement[] parts)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        parts.Select((part, i) => (part, i)).ToList().ForEach(x =>
        {
            if (x.i > 0 && x.part is FrameworkElement element && element.Margin == new Thickness(0)) element.Margin = new Thickness(6, 0, 0, 0);
            row.Children.Add(x.part);
        });
        return row;
    }

    // The mockup's buttons: a rounded face of its own (the toolbar's FlatButton has 4 DIP corners) inside a flat button,
    // so the click guard, the name and the handled click are Flat's.
    Button InboxButton(UIElement content, string name, Action press, Thickness padding, Brush fill, double radius, Brush? edge = null,
        Func<bool>? ignoredWhen = null)
    {
        var face = new Border
        {
            Child = content,
            Padding = padding,
            Background = fill,
            CornerRadius = new CornerRadius(radius),
            BorderBrush = edge,
            BorderThickness = new Thickness(edge is null ? 0 : 1),
        };
        var button = Flat(face, name, press, new Thickness(0), ignoredWhen);
        button.Background = Brushes.Transparent;
        button.BorderThickness = new Thickness(0);
        return button;
    }

    // THE SORT BUTTON (task b6afd4f1; Petre: "i want sorting in the inbox as well, by that hour as well, not necessarily by
    // cost", built as the Inbox board on the task's mockup drew it). Beside Filter: "Sort" in your order, the sort in one
    // word ("Longest", "Recent", "Costliest") and a blue edge while another sort is on, so a sorted Inbox never looks like the plain
    // one. The mockup's "Sort: longest first" was cut to the first word: the row also holds the workspace buttons, named
    // after the workspace and its group, and at the panel's narrowest (360 DIP) the long label pushed them under Filter.
    // The tooltip has the whole of it. A click opens its menu (OpenSortMenu). The sort is the List's too (TasksView.Sort,
    // TaskSorts has the rules).
    Button? sortButton;

    internal const string SortButtonName = "Sort";

    Button SortButton(TaskSort sort)
    {
        var sorted = sort != TaskSort.Own;
        var ink = sorted ? InboxLook.Ink : InboxLook.Ink2;
        var words = TaskSorts.Words(sort);
        var label = sort switch
        {
            TaskSort.LongestFirst => "Longest",
            TaskSort.RecentFirst => "Recent",
            TaskSort.CostliestFirst => "Costliest",
            TaskSort.CheapestFirst => "Cheapest",
            _ => "Sort",
        };
        var button = InboxButton(Text($"{label} ▾", 12, ink),
            SortButtonName, () => OpenSortMenu(), new Thickness(8, 4, 8, 4), Brushes.Transparent, 7, sorted ? InboxLook.Blue : null);
        button.Margin = new Thickness(0, 0, 4, 0);
        button.ToolTip = (sorted ? $"Sorted {words} under each caption. " : "")
            + "Order the lines under each caption by how long they have been in their state, or by what they cost";
        sortButton = button;
        return button;
    }

    /// <summary>
    /// The Sort button's menu (the tests open it here): your order, longest first, most recent first, costliest first, the
    /// sort in force ticked (cheapest first, which only the List's Cost header reaches, is ticked under its own name). A
    /// pick saves the sort (TasksWindowActions.SortBy). A line under them says that dragging is off while sorted.
    /// </summary>
    internal ContextMenu OpenSortMenu()
    {
        var shown = latest?.Sort ?? TaskSort.Own;
        var menu = new ContextMenu { PlacementTarget = sortButton, Placement = PlacementMode.Bottom };
        new[] { TaskSort.Own, TaskSort.LongestFirst, TaskSort.RecentFirst, TaskSort.CostliestFirst }
            .Concat(shown == TaskSort.CheapestFirst ? [TaskSort.CheapestFirst] : Array.Empty<TaskSort>())
            .ToList().ForEach(choice =>
            {
                var words = TaskSorts.Words(choice);
                var item = Item(char.ToUpperInvariant(words[0]) + words[1..], () => Actions?.SortBy?.Invoke(choice));
                item.IsChecked = shown == choice;
                menu.Items.Add(item);
            });
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = new TextBlock { Text = "While sorted, lines cannot be dragged" }, IsEnabled = false });
        OpenMenu(menu);
        return menu;
    }

    // THE ROW OF FILTERS THAT HIDE TASKS (task e11a8854, option C of the mockup https://claude.ai/artifact/7stEVc5XRD1gTqjwaqngf3),
    // drawn under "This workspace | Everywhere" while the Filter sheet is folded: "Only", a chip per hiding filter in the
    // sheet's order, then "· 72 hidden" while the totals are known. A chip's × (the whole chip is the button) turns its
    // filter off through the very action its control in the sheet calls, so it is the same as unticking it there. The
    // Claude chip wears the Claude switch's own orange edge and fill; the others the quiet raised face. It wraps, so a
    // narrow panel with several filters on grows a line rather than clipping a chip.
    UIElement HidingRow(TasksView view, InboxView inbox)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        // "Showing open and closed tasks": that status filter leaves nothing out (Deskbar task 43592bc5), so "Only" would be wrong.
        var only = Text(view.Filters.Any(f => f.On && f.Filter == TaskFilter.OpenAndClosed) ? "Showing" : "Only", 12, InboxLook.Ink3, FontWeights.Normal, new Thickness(0, 0, 6, 0));
        row.Children.Add(only);
        view.HidingFilters.ToList().ForEach(chip =>
        {
            var claude = chip.Filter == InboxFilter.Claude;
            var cross = InboxMarks.Icon("x", 11, claude ? Orange : InboxLook.Ink2);
            cross.Margin = new Thickness(6, 0, 0, 0);
            var button = InboxButton(Row(Text(chip.Label, 12, InboxLook.Ink), cross), $"Clear filter: {chip.Label}",
                () => ClearFilter(chip.Filter), new Thickness(10, 3, 7, 3),
                claude ? ClaudeOnFill : InboxLook.Raised, 999, claude ? Orange : InboxLook.Ink3);
            button.Margin = new Thickness(0, 2, 6, 2);
            button.ToolTip = "Turn this filter off";
            row.Children.Add(button);
        });
        // How many lines the filters take away, from the All card's two counts.
        if (view.InboxTotals is { } totals && totals[InboxTab.All] - inbox.Count(InboxTab.All) is var gone && gone > 0)
            row.Children.Add(Text($"· {gone} hidden", 12, InboxLook.Ink3, FontWeights.Normal, new Thickness(0, 2, 0, 2)));
        return row;
    }

    // A hiding filter's chip clicked: that filter back to the value that hides nothing, as its control in the sheet sets it.
    void ClearFilter(InboxFilter shown)
    {
        switch (shown)
        {
            case InboxFilter.Status: Actions?.Filter(TaskFilter.Open); break;
            case InboxFilter.Claude: Actions?.FilterClaude(ClaudeSessionFilter.Off); break;
            case InboxFilter.WaitingForMerge: Actions?.FilterWaitingForMerge?.Invoke(false); break;
            case InboxFilter.Host: Actions?.ClearServerFilter?.Invoke(); break;
            case InboxFilter.Person: Actions?.ClearPersonFilter?.Invoke(); break;
            case InboxFilter.Workspace: Actions?.FilterWorkspace(TaskWorkspaceFilter.All); break;
            case InboxFilter.Assignee: Actions?.FilterAssignee(TaskAssigneeFilter.All); break;
            default: Actions?.FilterGoal(Deskbar.Core.Goals.TaskGoalFilter.All); break;
        }
    }

    // A square icon button, the mockup's .ib: 30 DIP, 9 DIP corners.
    Button GlyphButton(string icon, string name, Action press, string tip, double size = 30, Func<bool>? ignoredWhen = null)
    {
        var glyph = InboxMarks.Icon(icon, size > 28 ? 16 : 15, InboxLook.Ink2);
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        var button = InboxButton(glyph, name, press, new Thickness(0), Brushes.Transparent, size > 28 ? 9 : 7, ignoredWhen: ignoredWhen);
        ((Border)button.Content).Width = size;
        ((Border)button.Content).Height = size;
        button.ToolTip = tip;
        return button;
    }
}
