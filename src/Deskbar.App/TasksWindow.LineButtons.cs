using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE LINE MENU'S ACTIONS ON THE LINE, AS MANY AS FIT (task 59b8f613; Petre, on a screenshot of a line's "⋯" menu: "move
// those context menu buttons to the task itself if there's space for them", then "a", option A of the mockup at
// https://claude.ai/artifact/XnnhzhfmVkzjYCTBCeKheh). A slim line's controls strip used to end at "⋯" with about 130 DIP of
// tile left empty after it at the default 460 DIP panel. The menu's actions now fill that room as icon buttons, in a
// fixed order, between Open Claude and "⋯":
//
//   Edit (E70F)  Open in window (E737)  Open in a new workspace (E7C4)  Add subtask (E710)  Assign to (E77B)
//   Related to (E71B)  Move to (E8DE)  Delete (E74D)
//
// Open in a new workspace (Deskbar task fdbc8832, TasksBoard.OpenInNewWorkspace) joined on 2026-12-10, right after Open in
// window, its sibling: Petre picked it "on the line's strip right after Open in window". Seven became eight, so a line
// gives up one more button at a given width than it did before.
//
// The order is the order they are given up in. Measured on a Claude task's line with a comment count: at 360 DIP (the
// narrowest panel) Edit alone, at 460 (the default) six, and all seven a little wider. FitStrip (below) does the fitting from the width it is given, so a line never decides it from numbers
// that might be stale. "⋯" stays last, right after the last button shown, and keeps every item: the menu is still the
// full list, for the buttons left off, for the Matrix (whose line has no room and gets none) and for the right-click.
// Left in the menu only: Status and Close (the tick), Snooze (the moon), Duplicate of, Goal and Open parent.
//
// Each action keeps its slot on every line, an empty slot where it does not apply (a closed task cannot be edited), so a
// button sits at the same x on every line, as every other column does. A full line has the room for all seven from about
// 940 DIP; narrower, its strip gives up buttons before the title goes under its readable floor (task 39d58e5b, FullColumns).
//
// The buttons are quiet like the comments and "⋯" (half strength until the line is hovered or picked, Quieten) and click
// like them (Small: the click guard, and the click kept from the line). A button whose action is a menu (Assign to, Move
// to, Delete) opens it under the button; Delete's menu holds "Delete for good", the same second step the "⋯" menu has.
//
// THE THREAD'S ROW STEPS ASIDE FOR THEM (task 1c17b7d6, related; Petre there: "i mean at the top, next to important,
// snooze, etc."). An open task's thread starts with a row of buttons (ThreadActions: Open in window, Open Claude or
// Start Claude on this, Add subtask). Each of those that the line right above shows is left out of the row, and the row
// goes once all of them are, so the same button is not drawn twice one under the other. On a narrow panel, where the
// line has no room for Open in window or Add subtask, those stay in the row (FollowLine).
public partial class TasksWindow
{
    // The slots, in the order they are given up in. The thread's row (FollowLine) reads two of them.
    const int EditSlot = 0;
    const int OpenInWindowSlot = 1;
    const int AddSubtaskSlot = 3;

    /// <summary>How many slots a line's strip has, "⋯" not counted. Internal for the tests.</summary>
    internal const int LineButtonSlots = 8;

    /// <summary>
    /// The words of "Open in a new workspace" on a task (Deskbar task fdbc8832, TasksBoard.OpenInNewWorkspace): the line
    /// menus' item, the line's and the Inbox line's buttons, and the page header's button.
    /// </summary>
    internal const string OpenInNewWorkspaceText = "Open in a new workspace";

    internal const string OpenInNewWorkspaceTip =
        "Open in a new workspace: this task's page in a new workspace right below this one, in its group. It goes away when you close the page, unless you rename it";

    // REEVALUATE IS AN ICON ON THE LINE, RIGHT AFTER THE CLAUDE ICON (task 3dd07539). Petre first said, of the "⋯" menu's
    // item, "move it as a button at the top"; put in the open thread's row of buttons, it stood alone on a row of its own
    // (the line's strip already covers that row's other buttons), and he picked "a refresh icon right after the orange
    // Claude icon, on every Claude task". On a full line it shares the action column with Open Claude (ReevaluateButton,
    // the column twice as wide while one is on show); on a slim line it is the first slot of the strip of the menu's
    // actions, which starts right after that column, so the narrowest panel gives up Edit rather than push "⋯" off the line
    // (SizeColumns, FitStrip.Lead). The thread's row keeps a copy only where the line does not show it: a Matrix line (no
    // action column), a line being edited, a slim strip too narrow for it (FollowLine). The panel's "⋯" menu
    // has no item; the bar's menu keeps one, since a bar line has neither.
    /// <summary>The words of the line's icon, the thread row's button and the bar menu's item (TaskService.Reevaluate).</summary>
    internal const string ReevaluateText = "Reevaluate";

    internal const string ReevaluateTip =
        "Reevaluate: ask Claude to check where this task really stands and follow it up: rebase or fix its pull request, settle a question already answered, mark finished work done, rewrite an old status line";

    // Whether Reevaluate is offered: an open task a Claude session has worked on (nobody to ask without one; a closed task
    // is history, Reopen comes first). The line and the row add their own condition: beside Open Claude, where there is a
    // session to reach.
    bool Reevaluates(TaskRowView row) =>
        row.Claudes && row.Status != TaskStatus.Closed && !row.Closing && Actions?.Reevaluate is not null;

    // THE STOP BUTTON (task e58a63c4; Petre: "add a stop button to the task which will stop the session, similar to what esc
    // does in terminal"): ends the turn Claude is on and leaves its session idle (ClaudeTaskActions.StopTurn). The Inbox
    // line's hover strip, a thread's comment box (right before send) and the line's menu offer it, and only while it has something to stop
    // (TaskRowView.StopsClaude: a background session of the task working, the halo's own rule). The floating bar
    // has none: it lists a Claude task only while the task needs Petre, which a working one does not.
    /// <summary>The words of the Stop button and its menu items (ClaudeTaskActions.StopTurn).</summary>
    internal const string StopClaudeText = "Stop Claude";

    // The line menu's Start anyway and Hold (task baf83d68; ClaudeTaskActions.StartAnyway and .Hold).
    internal const string StartAnywayText = "Start anyway";
    internal const string HoldText = "Hold";
    internal const string HoldUntilLimitsText = "Hold until the limits are back";

    // END AND END ALL SESSIONS (Deskbar-reports #32, mockup A, picked by Petre on 2026-12-04; ClaudeTaskActions.EndSessions,
    // the twin of `task end-sessions <id> [<session>]`). More than Stop Claude: the session's Claude process is ended, a
    // windowless one too, and the session is marked ended by the user so nothing wakes it on its own. That is why each
    // asks first, a Warning box defaulting to No: a VS Code or terminal window on the session loses its Claude. The task
    // page's session lines carry End (TaskDetailWindow.SessionLine); the page's "⋯" menu and the panel line's menu carry
    // End all sessions, with the count of what it would end (TaskRowView.EndableSessions) and only when that is above 0.
    internal const string EndSessionText = "End";

    internal const string EndSessionTip =
        "End this session: its turn stops and its Claude process is ended. The conversation stays; Open brings it back";

    /// <summary>The menus' item for End all sessions, with how many it would end.</summary>
    internal static string EndAllSessionsText(int count) => $"End all sessions ({count})";

    /// <summary>
    /// The yes-or-no before End on one session (<paramref name="sessionId"/>, shown by its first 8 characters) or End all
    /// sessions (<paramref name="count"/> of them, when no session is named). Yes only when the user says yes.
    /// </summary>
    internal static bool ConfirmEnd(Window? owner, Maybe<string> sessionId, int count)
    {
        var question = sessionId.HasValue
            ? $"End session {sessionId.Value[..Math.Min(8, sessionId.Value.Length)]}?\n\n"
                + "Its turn stops and its Claude process is ended, a windowless one too. A VS Code or terminal window on it loses Claude. "
                + "The conversation stays: Open brings it back."
            : count == 1
                ? "End 1 session of this task?\n\n"
                    + "Its turn stops and its Claude process is ended, a windowless one too. A VS Code or terminal window on it loses Claude. "
                    + "The conversation stays: Open brings it back."
                : $"End {count} sessions of this task?\n\n"
                    + "Their turns stop and their Claude processes are ended, windowless ones too. A VS Code or terminal window on one loses Claude. "
                    + "The conversations stay: Open brings one back.";
        var answer = owner is null
            ? MessageBox.Show(question, "Deskbar", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(owner, question, "Deskbar", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        return answer == MessageBoxResult.Yes;
    }

    /// <summary>
    /// What "End all sessions (N)" does once its menu has closed, on both "⋯" menus (the panel line's and the task page's):
    /// asks (ConfirmEnd), then ends every session End all sessions ends. A refusal shows on the task's line.
    /// </summary>
    internal static void EndAllSessions(Window? owner, Action<Guid, Maybe<string>> end, Guid taskId, int count)
    {
        if (ConfirmEnd(owner, Maybe<string>.None, count)) end(taskId, Maybe<string>.None);
    }

    internal const string StopClaudeTip =
        "Stop Claude: end the turn it is working on, as Esc does in a terminal. The session stays, idle, and your next comment picks it up";

    bool StopsClaude(TaskRowView row) =>
        row.StopsClaude && row.Status != TaskStatus.Closed && !row.Closing && Actions?.StopClaude is not null;

    // Whether a line's action column carries Reevaluate after Open Claude (and so is two buttons wide).
    bool ReevaluatesOnLine(TaskRowView row) => OpensClaude(row) && Reevaluates(row);

    // The line's Reevaluate icon: Segoe's "Refresh", U+E72C, in both icon fonts, quiet like the line's other buttons.
    Button? ReevaluateButton(TaskRowView row) =>
        ReevaluatesOnLine(row)
            ? Small(new TextBlock { Text = TaskMenuIcons.Reevaluate, FontFamily = IconFont, FontSize = 12, Foreground = Ink, VerticalAlignment = VerticalAlignment.Center },
                ReevaluateText, () => Actions?.Reevaluate?.Invoke(row.Id), ReevaluateTip)
            : null;

    // THE STATE ITSELF ASKS FOR A RECHECK (task c980f8c0). Petre, on a screenshot of a page's "Claude is idle": "clicking a
    // chip should tell the session to refresh, re-fetch, etc and potentially update the status", then "in the inbox list
    // as well as the task view". So the state a task shows is also the way to ask whether it is still true: the mark's
    // tile on an Inbox line and on the page, and the page's state words (or its deploy track), press Reevaluate, the same
    // TaskService.Reevaluate the refresh icon calls, which wakes the session to look again and posts "Asked Claude to
    // reevaluate the task." in the thread. Only where Reevaluate is offered (Reevaluates: an open task a session worked on);
    // elsewhere the state stays plain. A line's tile that is a tick box (a note, a finished task) stays one: there a click
    // closes (MarkTile). Named apart from the refresh icon, so a search for that button still finds exactly one.
    internal const string RecheckStateName = "Reevaluate from the state";

    // The tooltip: the state first, as the plain tile's tooltip had it, then what a click does.
    static string RecheckTip(string state) =>
        $"{state}. Click to ask Claude to check where this task really stands and follow it up: rebase or fix its pull request, settle a question already answered, mark finished work done, rewrite an old status line";

    // The state's face (an icon, the words, the deploy track) inside a quiet button that presses Reevaluate; null where
    // Reevaluate is not offered, so the caller keeps the face as it was.
    Button? RecheckButton(TaskRowView row, UIElement face, string state)
    {
        if (!Reevaluates(row)) return null;
        var button = Small(face, RecheckStateName, () => Actions?.Reevaluate?.Invoke(row.Id), RecheckTip(state));
        button.Padding = new Thickness(0);
        return button;
    }

    /// <summary>The words of the menu item and the line's button, which open the assignee's choices.</summary>
    internal const string AssignToText = "Assign to";

    /// <summary>The words of the menu item and the line's button, which open the workspace menu.</summary>
    internal const string MoveToText = "Move to…";

    /// <summary>The line's Delete button and the menu item, whose own menu holds "Delete for good".</summary>
    internal const string DeleteText = "Delete";

    /// <summary>Tagged for the tests: a line's strip of menu actions with "⋯" last (FitStrip).</summary>
    internal const string LineButtonsTag = "task-line-buttons";

    // Per line, rebuilt with the rows: its strip of buttons, which the thread's row under it follows.
    readonly Dictionary<Guid, FitStrip> lineButtons = [];

    // A line's strip: the eight slots, each its button or an empty slot where the action does not apply, then "⋯".
    // Matrix lines have none (Line calls this for List lines only).
    FitStrip LineButtons(TaskRowView row, Button more)
    {
        // A closed task is not edited and has no subtasks added (the menu's rule); a line in its undo window is closed in
        // all but name, and its buttons would act on a task about to go.
        var open = row.Status != TaskStatus.Closed && !row.Closing;
        var live = !row.Closing;
        var slots = new[]
        {
            IconButton(open, TaskMenuIcons.Edit, "Edit", "Edit the title and the description (F2)", _ => BeginRename(row.Id)),
            IconButton(open && Actions?.OpenWindow is not null, TaskMenuIcons.OpenInWindow, OpenInWindowText, "Read and edit the whole task in a window of its own",
                _ => Actions?.OpenWindow?.Invoke(row.Id)),
            IconButton(open && Actions?.OpenInNewWorkspace is not null, TaskMenuIcons.NewWorkspace, OpenInNewWorkspaceText, OpenInNewWorkspaceTip,
                _ => Actions?.OpenInNewWorkspace?.Invoke(row.Id)),
            // A press while this line's box or picker is already open leaves it alone: starting it again would clear what
            // was typed and the pictures pasted into it (review of this change). The thread's own Add subtask leaves its
            // row while the box is open for the same reason.
            IconButton(open && Actions?.SubtaskParent is not null, TaskMenuIcons.AddSubtask, FloatingBar.AddSubtaskText, "Add a subtask under this task",
                _ =>
                {
                    if (subtaskUnder != row.Id) BeginSubtaskAdd(row.Id);
                }),
            IconButton(live, TaskMenuIcons.AssignTo, AssignToText, $"Assigned to {row.Assignee.Name}: change who it is on", button => OpenAssignMenu(row.Id, button)),
            IconButton(live && Actions?.LinkCandidates is not null, TaskMenuIcons.RelatedTo, RelatedToText, "Link a related task", _ =>
            {
                if (linking is not { Kind: LinkPick.Related } picking || picking.Task != row.Id) BeginLink(row.Id, LinkPick.Related);
            }),
            IconButton(live, TaskMenuIcons.MoveTo, MoveToText, "Move it to another workspace", button => OpenMoveMenu(row.Id, row.Place.Workspace, button)),
            IconButton(live, TaskMenuIcons.Delete, DeleteText, "Delete it, after one more click", button => OpenDeleteMenu(row.Id, button)),
        };
        // On a slim board with a Reevaluate on show, every line's strip leads with its slot (task 3dd07539, SizeColumns): the
        // icon right after the Claude icon on a Claude line, a gap on the others so their buttons keep one x. Given up last,
        // as the first slot is.
        var lead = reevaluateLeads ? 1 : 0;
        var strip = new FitStrip(ButtonColumn) { Tag = LineButtonsTag, VerticalAlignment = VerticalAlignment.Center, Lead = lead };
        // An empty element holds a slot the action does not apply to, so the next button stays at its own x.
        (lead == 1 ? slots.Prepend(ReevaluateButton(row)) : slots)
            .Select(button => (UIElement?)button ?? FitStrip.Gap()).ToList().ForEach(slot => strip.Children.Add(slot));
        strip.Children.Add(more);
        lineButtons[row.Id] = strip;
        return strip;
    }

    // One icon button of the strip, or none where its action does not apply. The press gets the button, the anchor of
    // the menu it may open.
    Button? IconButton(bool applies, string glyph, string name, string tip, Action<Button> press)
    {
        if (!applies) return null;
        Button? button = null;
        button = Small(new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 12, Foreground = Ink, VerticalAlignment = VerticalAlignment.Center },
            name, () => press(button!), tip);
        return button;
    }

    // START CLAUDE ON THE LINE: the action column's button on a task no Claude session has joined, where a Claude task has
    // Open Claude (OpenClaudeButton). The "⋯" menu has the same pair, one or the other (task b6f068b1). It wears the
    // same mark as Open Claude, in the plain ink (ClaudeMark below).
    Button? StartClaudeButton(TaskRowView row) =>
        StartsClaude(row) && Actions?.StartClaude is { } start
            ? Small(ClaudeMark(hasSession: false),
                StartClaudeText, () => start(row.Id), "Start Claude on this: a background session with the task as its first message")
            : null;

    // ONE MARK FOR BOTH CLAUDE BUTTONS, TOLD APART BY COLOUR (task 5e02e99f; Petre, on the line's Open Claude icon, an
    // arrow leaving a box, and the play triangle a task without a session had in the same column: "this and another icon,
    // both opening claude", then "keep them on the same spot, give them claude icon and differentiate by color",
    // "whether it has a claude session or not"). The two were different pictures for what he reads as one thing, and the
    // arrow also looked like "Open in window" two slots along. So the column has one picture, a spark of twelve rays:
    //   * orange (ClaudeSessionInk) on a task that has a session: the button is Open Claude and goes to it;
    //   * the plain ink every other icon button has, on a task with none: the button is Start Claude on this.
    // The name and the tooltip still say which of the two it is. The spark is drawn here, a stroked path, because the
    // icon fonts have no such glyph; it is a spark of our own, not Anthropic's artwork.
    internal const string ClaudeMarkTag = "claude-mark";

    /// <summary>The mark's colour on a task that has a Claude session (Open Claude). Internal for the tests.</summary>
    internal static readonly Brush ClaudeSessionInk = Frozen(0xFF, 0xD9, 0x77, 0x57);

    /// <summary>The mark's colour on a task with no session yet (Start Claude on this): the other icon buttons' ink.</summary>
    internal static Brush ClaudeNoSessionInk => Ink;

    // Twelve rays about the centre of a 12 DIP box, every 30 degrees, long and short in turn and a little uneven, so it
    // reads as a hand-drawn spark and not as a gear or a loading wheel. Frozen: one geometry for every line.
    internal static readonly Geometry ClaudeSpark = Spark();

    static Geometry Spark()
    {
        double[] reach = [5.6, 4.3, 5.2, 4.6, 5.6, 4.2, 5.3, 4.5, 5.6, 4.3, 5.1, 4.6];
        const double centre = 6, hub = 1.5;
        var spark = new StreamGeometry();
        using (var draw = spark.Open())
            reach.Select((length, i) => (length, angle: (i * 30 - 90) * Math.PI / 180)).ToList().ForEach(ray =>
            {
                draw.BeginFigure(new Point(centre + hub * Math.Cos(ray.angle), centre + hub * Math.Sin(ray.angle)), isFilled: false, isClosed: false);
                draw.LineTo(new Point(centre + ray.length * Math.Cos(ray.angle), centre + ray.length * Math.Sin(ray.angle)), isStroked: true, isSmoothJoin: false);
            });
        spark.Freeze();
        return spark;
    }

    System.Windows.Shapes.Path ClaudeMark(bool hasSession) => new()
    {
        Tag = ClaudeMarkTag,
        Data = ClaudeSpark,
        Width = 12,
        Height = 12,
        Stroke = hasSession ? ClaudeSessionInk : ClaudeNoSessionInk,
        StrokeThickness = 1.3,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        SnapsToDevicePixels = false,
        VerticalAlignment = VerticalAlignment.Center,
    };

    // Whether a line has the Start Claude button: an open task no session has joined, or one whose session cannot be
    // opened any more (task 6a57f59b, TaskRowView.OpensSession: its worktree removed, its transcript gone), while Deskbar
    // can start one. Exactly the lines OpensClaude leaves out, so the column has one Claude button, never both. Not while a
    // start of the task is in flight (task ef2b68c9, TaskRowView.Starting): a click then only gets the same session.
    bool StartsClaude(TaskRowView row) =>
        !row.OpensSession && !row.Starting && !row.Closing && row.Status != TaskStatus.Closed && Actions?.StartClaude is not null;

    // The assignee's choices under the line's button, as the "⋯" menu's "Assign to" submenu lists them.
    // Internal, answering the menu, for the tests.
    internal ContextMenu OpenAssignMenu(Guid id, UIElement anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        AssignItems(id).ForEach(item => menu.Items.Add(item));
        OpenMenu(menu);
        return menu;
    }

    // Me and Claude, the task's own ticked (Ruling 57). The "⋯" menu's submenu and the line's button share them.
    List<MenuItem> AssignItems(Guid id)
    {
        var assignee = RowFor(id)?.Assignee;
        return new[] { Assignee.Me, Assignee.Claude }.Select(who =>
        {
            var item = Item(who.Name, () => Actions?.Assign(id, who));
            item.IsChecked = assignee == who;
            return item;
        }).ToList();
    }

    // "Delete for good" under the line's Delete button: deleting cannot be undone, so the button takes the same second,
    // deliberate step as the "⋯" menu's Delete submenu. Internal, answering the menu, for the tests.
    internal ContextMenu OpenDeleteMenu(Guid id, UIElement anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        menu.Items.Add(Item("Delete for good", () => Actions?.Delete(id)));
        OpenMenu(menu);
        return menu;
    }

    // The thread's row of buttons follows the line above it: each button whose twin the line shows is collapsed, and the
    // row too once none is left (see the top of this file). Called while the thread is built, after its line, and again
    // each time the line's strip fits a different number of buttons (a resize). The line always has its Claude button,
    // Open Claude on a Claude task (the thread's Open Claude needs one) and Start Claude on a task with no session; the
    // thread's Start Claude on a Claude task whose session expired has no twin on the line and stays. While the line is
    // being edited its controls are put away (ControlsUnderTitle collapses a slim line's strip), so the Claude button then
    // stays in the row (review of this change); Open in window and Add subtask follow the strip, which fits nothing then.
    void FollowLine(WrapPanel actions, TaskRowView row, FitStrip strip)
    {
        var buttons = actions.Children.OfType<Button>().ToList();
        var editing = renaming == row.Id;
        bool OnLine(Button button, int fitted) => AutomationProperties.GetName(button) switch
        {
            OpenInWindowText => fitted > strip.Lead + OpenInWindowSlot && strip.Children[strip.Lead + OpenInWindowSlot] is Button,
            ThreadAddSubtaskText => fitted > strip.Lead + AddSubtaskSlot && strip.Children[strip.Lead + AddSubtaskSlot] is Button,
            OpenClaudeText => !editing,
            StartClaudeText => !editing && StartsClaude(row),
            // The line has Reevaluate beside Open Claude: on a full line in the action column, always on show, so the row
            // leaves it out as it does Open Claude; on a slim line as its strip's first slot, while the strip shows it.
            ReevaluateText => strip.Lead == 0 ? !editing : fitted > 0 && strip.Children[0] is Button,
            _ => false,
        };
        strip.Fitted.Subscribe(fitted =>
        {
            buttons.ForEach(button => button.Visibility = OnLine(button, fitted) ? Visibility.Collapsed : Visibility.Visible);
            actions.Visibility = buttons.Any(button => button.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    // For the tests: how many of a line's menu buttons its strip shows now (null for a line with no strip).
    internal int? LineButtonsShown(Guid id) => lineButtons.TryGetValue(id, out var strip) ? strip.Shown : null;
}

/// <summary>
/// A row of equal slots that shows as many of its children as its width allows, in order, and always its last child
/// right after the shown ones (task 59b8f613: a task line's menu actions, then "⋯"). The children it has no room for are
/// arranged past its right edge and clipped away, so they are neither drawn nor hit. <see cref="Fitted"/> reports how
/// many of the leading children show, again whenever that changes.
/// </summary>
//
// Measured with the width it is given: in a star column (the slim line's strip) that is the room the line has left; in a
// fixed column (the full line's) it is enough for all. With no limit (infinite width), all show.
internal sealed class FitStrip : Panel
{
    readonly double slot;
    readonly BehaviorSubject<int> fitted = new(0);

    public FitStrip(double slotWidth)
    {
        slot = slotWidth;
        ClipToBounds = true;
    }

    /// <summary>How many slots come before the menu's actions (a slim line's Reevaluate, task 3dd07539): 0 or 1.</summary>
    public int Lead { get; init; }

    /// <summary>
    /// How many children at the end always show, after the leading ones that fit (task 180e68c0): 1, "⋯", on a line and in
    /// a task window; 2 on a task page in the docked panel, "⋯" then the panel's ×. The trailing children are never given
    /// up as the strip narrows; they stand in their order right after the last leading child shown.
    /// </summary>
    public int Tail { get; init; } = 1;

    // The trailing children there are: Tail, or fewer on a strip with fewer children (a closing task's page: the × alone).
    int Tails => Math.Min(Tail, Children.Count);

    /// <summary>
    /// Mirrored (task 36df8809, the task page's header): the first child stands right next to the last one and the rest
    /// follow it leftwards, so the children given up as the strip narrows are the ones furthest from the last child.
    /// </summary>
    public bool FromRight { get; init; }

    /// <summary>How many of the leading children show now, and each change after.</summary>
    public IObservable<int> Fitted => fitted.DistinctUntilChanged();

    /// <summary>How many of the leading children show now.</summary>
    public int Shown => fitted.Value;

    // The leading children that fit beside the last one in this width. A DIP of slack, so layout rounding at a scaling
    // other than 100% (a device pixel off a column capped at exactly the slots' width) does not drop the last button.
    // A gap at the END of the ones that fit is not shown (task 3dd07539): the last child moves up to right after the last
    // real one. Gaps between real ones stay, so a button keeps its x on every line; only a trailing gap would push the
    // last child one slot further than on the line above for nothing (the review of task 3dd07539: a slot that is a gap
    // on nearly every line left every full line a blank slot before "⋯").
    int SlotsIn(double width)
    {
        var fit = double.IsInfinity(width) ? Children.Count - Tails : Math.Clamp((int)Math.Floor((width + 1) / slot) - Tails, 0, Math.Max(0, Children.Count - Tails));
        return Enumerable.Range(0, fit).LastOrDefault(i => !IsGap(Children[i]), -1) + 1;
    }

    /// <summary>An empty slot: holds the place of an action that does not apply to this line, so the next keeps its x.</summary>
    public static FrameworkElement Gap() => new() { Tag = GapTag };

    const string GapTag = "fit-strip-gap";

    static bool IsGap(UIElement child) => child is FrameworkElement { Tag: GapTag };

    protected override Size MeasureOverride(Size available)
    {
        var height = Children.OfType<UIElement>().Select(child =>
        {
            child.Measure(new Size(slot, available.Height));
            return child.DesiredSize.Height;
        }).DefaultIfEmpty(0).Max();
        return new Size((SlotsIn(available.Width) + Tails) * slot, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var shown = SlotsIn(finalSize.Width);
        var firstTail = Children.Count - Tails;
        // Shown: one slot each from the left (mirrored: from the last leading child leftwards, the first child nearest it).
        // The trailing children ("⋯", and a docked page's ×): the slots after them, in order. The rest: past the edge, clipped.
        double ShownAt(int i) => FromRight ? (shown - 1 - i) * slot : i * slot;
        Children.OfType<UIElement>().Select((child, i) => (child, i)).ToList().ForEach(c => c.child.Arrange(new Rect(
            c.i >= firstTail ? (shown + c.i - firstTail) * slot : c.i < shown ? ShownAt(c.i) : finalSize.Width + (c.i + 1) * slot, 0, slot, finalSize.Height)));
        if (shown != fitted.Value) fitted.OnNext(shown);
        return finalSize;
    }
}
