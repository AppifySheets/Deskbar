using CSharpFunctionalExtensions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// ONE LINE OF THE INBOX (Deskbar task 740a2231, slice 1; spec "A line"; the mockup's .cv). From the left: the state mark in
// a MarkSize (28 DIP) rounded square, then the title (two rows at most, whole in the tooltip), then one line of text with the
// workspace chip at its right end, and at the right the time with the small marks under it.
//
//   the mark     one shape per state (InboxMarks). A note's mark IS its tick box, and so is a finished task's tick: a
//                click closes it, with the six seconds of Undo the List gives (TickOf's Undo sits in its place
//                meanwhile). Every other mark is a picture.
//   the title    13.5, bold when the task needs you or is important, italic when urgent (Ruling 59), struck through in
//                its undo window. A subtask drawn under its parent is indented and starts with "↳".
//   the chip     the workspace's full name with a dot in its colour; a click opens the same move menu as the List's chip
//                (OpenMoveMenu). It ends the line under the title, not the title's own row (KeepChipClearOfButtons).
//   the text     the question while it waits, else the status line (three dots in front while Claude works), else the
//                description's first line; "no live session" as the List says it (the row's Detail).
//   the time     how long the state has lasted, in the panel's short form ("34m", "2h3m"; TaskAge), amber when the task
//                needs you, rewritten once a minute (RefreshInboxTimes).
//   the cost     left of the time, on its row, what the task's sessions spent on it ("$25.69", task b6afd4f1), when any is recorded.
//   small marks  important, urgent, a pull request, the subtasks' count, a related or duplicate link, the comments' count.
//   buttons      while the pointer is on the line, and while it is the selected one: Open Claude or Start Claude on this,
//                Reevaluate, Open in window, Pin (or Unpin), Snooze, Close, and "⋯" for the line's whole menu (OpenMenuFor), which a
//                right-click anywhere on the line opens too.
//
// The line's own wiring is the List line's (TasksWindow.Line), calling the same methods: a click opens the task's page
// (Actions.OpenPage), a double-click goes to its workspace and session (Actions.Go), a press arms the drag (DragPress,
// dragLines; the lines are in the List's own panel, so the drag code sees them as List lines), and every button takes the
// click guard. Only the drawing is the Inbox's.
public partial class TasksWindow
{
    // The lines on show: the line, its mark's square and its buttons, so the selection is painted in place
    // (PaintInboxSelection); and each line's time, rewritten once a minute.
    // Fit keeps the chip clear of the buttons, or puts it back at the end, after the buttons' visibility is set
    // (KeepChipClearOfButtons).
    readonly Dictionary<Guid, (Button Line, Border Tile, FrameworkElement Buttons, Action Fit)> inboxLines = [];
    readonly Dictionary<Guid, (TextBlock Text, DateTimeOffset Since)> inboxTimes = [];

    internal const string InboxMarkTag = "inbox-mark";
    internal const string InboxTimeTag = "inbox-time";
    internal const string InboxCostTag = "inbox-cost";
    internal const string InboxTextTag = "inbox-text";
    internal const string InboxButtonsTag = "inbox-buttons";

    /// <summary>The automation name of the Close button among an Inbox line's buttons.</summary>
    internal const string CloseTaskText = "Close task";

    // drawnBelow: the subtasks drawn on a line of their own right under their parent in this draw (DrawInbox works it
    // out), which the parent's list of subtasks leaves out (SubtaskShelfOnLine, task 1e2cae2b).
    Button InboxLineOf(TaskRowView row, InboxLine line, IReadOnlySet<Guid> drawnBelow)
    {
        var needsYou = line.Mark is InboxMark.Asks or InboxMark.ReadyToMerge or InboxMark.WentQuiet or InboxMark.WaitsForDeploy;
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(MarkSize) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tile = MarkTile(row, line);
        tile.VerticalAlignment = VerticalAlignment.Top;
        grid.Children.Add(tile);

        var middle = new StackPanel { Margin = new Thickness(9, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
        // The title has a row of its own, the whole width of the middle: the chip is not on it, so the buttons coming out
        // over the line's right end never make it wrap differently (task a5d67887, "hovering over the task wraps text").
        middle.Children.Add(renaming == row.Id ? TextOf(row).Title : InboxTitle(row, needsYou));
        // The next row: the one line of text, with the chip at its right end. A line with no text still has the row, the
        // chip alone at its right end. With a one-row title, title and chip take a few DIP more than the 28 DIP mark; a two-row title
        // with no text (a long note) is a row taller than it was, the price of a title that never moves on hover.
        var text = InboxText(row, line);
        var chipRow = new DockPanel { LastChildFill = text is not null };
        // Both chips take this line's own click guard (LineGuard, Deskbar task 1e599374), as the hover buttons do.
        var chip = (FrameworkElement)WithHostChip(row, InboxChip(row, LineGuard(row.Id)), LineGuard(row.Id));
        DockPanel.SetDock(chip, Dock.Right);
        chipRow.Children.Add(chip);
        if (text is not null) chipRow.Children.Add(text);
        middle.Children.Add(chipRow);
        if (row.Problem is { Length: > 0 } problem) middle.Children.Add(ProblemOf(problem));
        // A parent lists its subtasks under its own text, every one in its state (task acd0897e, SubtaskShelfOnLine).
        if (SubtaskShelfOnLine(row, drawnBelow) is { } shelf) middle.Children.Add(shelf);
        Grid.SetColumn(middle, 1);
        grid.Children.Add(middle);

        var right = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        var time = new TextBlock
        {
            Tag = InboxTimeTag,
            Text = TaskAge.Format(Now() - line.Since),
            FontSize = 12,
            Foreground = needsYou ? InboxLook.Amber : InboxLook.Ink3,
            FontWeight = needsYou ? FontWeights.SemiBold : FontWeights.Normal,
            HorizontalAlignment = HorizontalAlignment.Right,
            ToolTip = $"{LineWords(row, line.Mark)} since {line.Since.ToLocalTime():d MMM, HH:mm}",
        };
        inboxTimes[row.Id] = (time, line.Since);
        // THE COST BESIDE THE TIME (task b6afd4f1, the Inbox board Petre picked): what the task's sessions spent on it, small
        // and grey, with the chip's breakdown on hover; nothing for a task with no cost recorded. It is what "costliest
        // first" in the Sort menu orders by (TaskSorts.DollarsOf).
        // It sat on a row of its own under the time until Deskbar task ab38177a ("reduce vertical whitespace between
        // items"): time, cost and small marks stacked to about 54 DIP while the title and its text take about 37, so on
        // every line with a cost the right column alone set the line's height and left a blank band under the text. On
        // one row with the time, the column is time row plus marks row, about the middle's height, and a line is about
        // 12 DIP shorter. The cost goes first, so the time keeps its place at the right end where the eye looks for it.
        var top = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (row.Cost is { } cost)
            top.Children.Add(new TextBlock
            {
                Tag = InboxCostTag,
                Text = TaskCostText.Dollars(cost.Dollars),
                FontSize = 10.5,
                Foreground = InboxLook.Ink3,
                // Baseline-ish with the 12 DIP time beside it: bottom-aligned, then 1 DIP up from the time's descent.
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 6, 1),
                ToolTip = TaskCostText.Breakdown(cost),
            });
        top.Children.Add(time);
        right.Children.Add(top);
        right.Children.Add(SmallMarks(row, line));
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);

        var buttons = LineButtonsOf(row);
        Grid.SetColumn(buttons, 1);
        Grid.SetColumnSpan(buttons, 2);
        grid.Children.Add(buttons);
        // A line being renamed is fitted too: only the chip's row moves, never the title's editor above it.
        var fit = KeepChipClearOfButtons(grid, middle, chipRow, chip, buttons);

        // A line in its undo window is quiet, all but its Undo.
        if (row.Closing) grid.Children.OfType<UIElement>().Where(part => !ReferenceEquals(part, tile)).ToList().ForEach(part => part.Opacity = 0.45);

        var button = new Button
        {
            Tag = row.Id,
            // A task running on a paired server wears a 1 DIP cyan ring and no fill of its own (Deskbar task 01a5a5b8,
            // InboxLook.ServerRing; it was a wash over the whole line before). The ring is on this inner border, not on the
            // button: the template draws its hover face over the button's own Background, and the selection and the glow
            // paint that Background, so the ring, on top, shows through the hover, the selection and the glow alike, with
            // nothing else to keep in step. Its padding gives the ring's DIP back, so the line's content does not move.
            Content = new Border
            {
                // Compact since task 74062a9a: 5 DIP above and below, 8 at the sides, each 1 less under a server's ring.
                // A task other people are involved in (Deskbar task f196b3b9) wore a rose ring here for a day; Petre did not
                // like it (Deskbar task 479d40e9, "don't like that ring"), so the line has none of its own now. The rose edge
                // on its mark tile, the person mark and the "With others" section on top still set it apart.
                Padding = Ringed(row) ? new Thickness(7, 4, 7, 4) : new Thickness(8, 5, 8, 5), Child = grid, CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(Ringed(row) ? 1 : 0),
                BorderBrush = row.Host.HasValue ? InboxLook.ServerRing : null,
            },
            Template = (ControlTemplate)FindResource("InboxLineButton"),
            Background = Brushes.Transparent,
            Margin = new Thickness(row.Nested ? 30 : 6, 0, 6, 1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Focusable = false,
            Cursor = Cursors.Hand,
            // No tooltip on the line itself: it only repeated the title the line already shows in bold (Petre, task
            // e0c4fb3f, "that hover text seems redundant"). A title cut at two lines reads whole on the task's page, one
            // click away. The parts inside the line (mark tile, time, chip, small marks) keep their own tips.
        };
        AutomationProperties.SetName(button, row.Title);
        AutomationProperties.SetItemStatus(button, LineWords(row, line.Mark));
        inboxLines[row.Id] = (button, tile, buttons, fit);
        button.MouseEnter += (_, _) =>
        {
            buttons.Visibility = Visibility.Visible;
            fit();
        };
        button.MouseLeave += (_, _) =>
        {
            buttons.Visibility = Picked(row.Id) ? Visibility.Visible : Visibility.Hidden;
            fit();
        };
        // The List line's press (TasksWindow.Line): a double-click goes to the task's workspace and session, a single press
        // arms the drag, and the click guard counts the press.
        button.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2 && !row.Closing && row.Status != TaskStatus.Closed && renaming != row.Id && IsTheLinesOwn(button, e.OriginalSource))
            {
                e.Handled = true;
                Actions?.Go(row.Id);
                return;
            }
            pressClicks = e.ClickCount;
            DragPress(row.Id, DragMouse.Position(e, DragSurface));
        };
        dragLines[row.Id] = (row.Quadrant, row.Status.IsPinned() && !row.Closing, row.Closing || row.Status == TaskStatus.Closed, row.Nested,
            row.Closing ? TaskDropTarget.Part.None : TaskDropTarget.PartOf(row.Status, row.Delivery.Shipping));
        button.PreviewMouseRightButtonUp += (_, e) =>
        {
            if (renaming == row.Id) return;
            e.Handled = true;
            OpenMenuFor(row.Id, atPointer: true);
        };
        button.Click += (_, _) =>
        {
            // Dropped only when THIS line moved in the last half second, not when any line did (LineClickIgnored, Deskbar
            // task 929c1ed3: "some clicks on the inbox items ... are missed").
            if (LineClickIgnored(row.Id) || row.Closing || renaming == row.Id)
            {
                if (ClickTrace.On) ClickTrace.Write($"tasks window: inbox line click dropped {FloatingBar.FirstLine(row.Title)}");
                return;
            }
            OpenInboxPage(row.Id);
        };
        return button;
    }

    // A line's state in words, for its tooltips: the mark's words, except that an idle line whose session waits for the
    // runs Deskbar follows on its merge says what it waits for (task 6467ebcd, RepoWatch.RunWaitOf), as its page does; so
    // does one waiting on a command or a Monitor of its own (Deskbar task a4094a85, TaskRowView.WaitsInBackground).
    static string LineWords(TaskRowView row, InboxMark mark) =>
        mark is InboxMark.Idle or InboxMark.MergedNotRunning && row.WaitsForRuns is { } wait ? wait.Words
        : mark == InboxMark.Idle && row.WaitsInBackground is { } background ? background : InboxMarks.WordsOf(mark);

    // The state mark in its rounded square. A note's square is its tick box (Close, with Undo); a line in its undo window
    // has the Undo sign there, as the List's tick column has.
    // A queued start of a task no session has worked on yet (task 0a64f87a): the queue mark on what was Not started's line,
    // closeable from its tile as that one is. A queued RESUME has a session and stays a plain mark, as its idle line was.
    // A task held before any session took it up (task 5e98db4d, InboxMark.HeldByYou) wore Not started's ring before it had a
    // mark of its own, so it keeps that line's close too.
    static bool QueuedUnstarted(TaskRowView row, InboxLine line) => line.Mark is InboxMark.WaitsForSlot or InboxMark.HeldByYou && !row.Claudes;

    // A line whose tile would be its close (a note, a finished task, a queued start...) while open subtasks hold that close
    // back (TaskRowView.CloseHeldBy, task a718f630). Its tile is the plain mark (MarkTile), and since task acd0897e its text
    // starts with why (InboxText): the reason was only the tile's tooltip, so a finished parent read as closeable and
    // simply did not close.
    // An evergreen task (Deskbar task 8e5b3ab2, TaskItem.Evergreen) is held the same way: no tile to tick, Close in its menu.
    static bool HeldFromClose(TaskRowView row, InboxLine line) =>
        (row.CloseHeldBy > 0 || row.Evergreen) && (line.Mark is InboxMark.Note or InboxMark.NotStarted or InboxMark.Finished or InboxMark.FinishedNotRunning or InboxMark.DeployUnchecked || QueuedUnstarted(row, line));

    // Whether a line wears a 1 DIP ring: only the server's cyan (task 01a5a5b8). A with-others task's rose ring is gone
    // (Deskbar task 479d40e9); its mark tile keeps the rose edge.
    static bool Ringed(TaskRowView row) => row.Host.HasValue;

    // A QUESTION FROM A PERSON (Deskbar task f196b3b9, "a distinct look, not a question"): a task other people are involved in
    // that asks wears the rose person mark instead of the amber "?" bubble, and says why on hover. Every other state keeps
    // its own mark (working, finished, to merge...), since the state is still worth seeing; the tile's rose edge says
    // "a person waits" in every state (the line's rose ring was taken off, Deskbar task 479d40e9).
    static bool PersonAsks(TaskRowView row, InboxLine line) => row.WithOthers && line.Mark == InboxMark.Asks;

    // The room inside a mark tile: a with-others task's tile spends 1 DIP a side on its rose edge, so a button filling the tile
    // is that much smaller, or WPF would lay it out from the top left and clip its hover fill (review of Deskbar task f196b3b9).
    static double InsideTile(TaskRowView row) => row.WithOthers ? MarkSize - 2 : MarkSize;

    internal const string PersonAsksWords = "Others are involved: a person is waiting on your answer";

    Border MarkTile(TaskRowView row, InboxLine line)
    {
        var tile = new Border
        {
            Tag = InboxMarkTag,
            Width = MarkSize,
            Height = MarkSize,
            CornerRadius = new CornerRadius(9),
            Background = InboxLook.Raised,
            ToolTip = PersonAsks(row, line) ? PersonAsksWords : LineWords(row, line.Mark),
            // The rose edge of a with-others task's tile (Deskbar task f196b3b9): on the border, not the fill, so the hover and
            // selection fills (PickInboxLine's Raised / RaisedHot) never wash it out.
            BorderThickness = new Thickness(row.WithOthers ? 1 : 0),
            BorderBrush = row.WithOthers ? InboxLook.OthersRose : null,
        };
        var icon = PersonAsks(row, line)
            ? InboxMarks.Icon("person", 15, InboxLook.OthersRose, InboxLook.Raised)
            : InboxMarks.Icon(InboxMarks.IconOf(line.Mark), 15, InboxMarks.InkOf(line.Mark), InboxLook.Raised, turning: line.Mark == InboxMark.Working);
        if (row.Closing)
            tile.Child = Centred(TickOf(row.Id, row.Status, row.Closing, ""));
        // A parent with an open subtask is not closeable (task d73038e1, TaskViews.FinishedWaitsForSubtasks' comment): its
        // tile is the plain mark, not a tick to click, and says why on hover. Not the recheck branch below either, which
        // would turn a finished task's mark into a "recheck" it never had.
        // Only the subtasks its close would not take along count (TaskRowView.CloseHeldBy, task a718f630).
        else if (HeldFromClose(row, line))
        {
            tile.Child = Centred(icon);
            tile.ToolTip = $"{InboxMarks.WordsOf(line.Mark)}. {(row.CloseHeldBy > 0 ? TaskViews.CloseSubtasksFirst(row.CloseHeldBy) : TaskViews.EvergreenTickTip)}";
        }
        // Claude's task no session took up (task 72358c2f) closes from its tile as the note it used to be listed as did, and
        // so does one whose start is queued (task 0a64f87a, QueuedUnstarted): it wore Not started's ring before it had a mark
        // of its own, and a queue of 26 should not lose its close.
        else if (line.Mark is InboxMark.Note or InboxMark.NotStarted or InboxMark.Finished or InboxMark.FinishedNotRunning or InboxMark.DeployUnchecked || QueuedUnstarted(row, line))
        {
            // The note's box closes it (TickOf's Close: Actions.Close, the click guard, the board's refusal for a parent with
            // open subtasks), drawn as the mockup's empty box. A finished task's tick closes it the same way: it is drawn
            // as a tick in a circle, which reads as a tick box, and a click on it used to open the page instead (Luka on
            // build 4: "I had impression that if task is finished I could click on this tick and task would close").
            var close = Small(icon, "Close", () => Actions?.Close(row.Id), TaskViews.TickTip(row.Claudes, row.CloseHeldBy, row.ClaudeWorking, carriesDone: row.SubtaskCount > 0));
            close.Padding = new Thickness(0);
            close.Width = InsideTile(row);
            close.Height = InsideTile(row);
            close.HorizontalAlignment = HorizontalAlignment.Stretch;
            tile.Child = close;
        }
        // Any other state asks the session to recheck it on a click (task c980f8c0, RecheckButton), where there is one to ask.
        // The face is made once: the icon can have one parent, so a second Centred(icon) after a refusal would throw.
        else
        {
            var face = Centred(icon);
            // The button covers the tile, so its tooltip is the one shown: it takes the line's words (task 6467ebcd).
            if (RecheckButton(row, face, PersonAsks(row, line) ? PersonAsksWords : LineWords(row, line.Mark)) is { } recheck)
            {
                recheck.Width = InsideTile(row);
                recheck.Height = InsideTile(row);
                recheck.HorizontalAlignment = HorizontalAlignment.Stretch;
                tile.Child = recheck;
            }
            else tile.Child = face;
        }
        return tile;
    }

    static FrameworkElement Centred(UIElement part) =>
        new Grid { Children = { part }, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    // THE PRIORITY ARROW (Deskbar task 861bbb5a, the approved mockup): an upward arrow in the priority orange before the
    // title of a priority task's line, on the panel's and the bar's Inbox lines alike, upright and not struck through
    // whatever the title's own style. Its tooltip is the title's; the page's checkbox says the rest.
    internal static Run PriorityArrow() =>
        new("\u2191 ") { Foreground = PriorityInk, FontWeight = FontWeights.Bold, FontStyle = FontStyles.Normal };

    // THE EVERGREEN MARK (Deskbar task 81c9650c, Petre: "always show that a task is evergreen on the list as well"). An
    // evergreen task (Deskbar task 8e5b3ab2, TaskItem.Evergreen) said so only on its page's checkbox, in its menu and in
    // its tile's tooltip, so on the list it read as an ordinary task whose tick had gone faint. Now its line's title
    // opens with the evergreen glyph, the same Sync arrows its menu item wears (TaskMenuIcons.Evergreen), in the green
    // of the page's ticked checkbox (EvergreenInk), the way a priority task's opens with the orange arrow (PriorityArrow).
    // On the panel's and the bar's Inbox lines alike, always, not only under the pointer: it says what the task IS.
    // Upright and normal weight whatever the title's own style; the tooltip on the glyph says what it means.
    // `fontSize`: the glyph's size, a little under the title's so it sits inside the line box: 11 against the panel
    // title's 13, and the bar passes its own, scaled with its text-size setting (FloatingBar.InboxBarTitle).
    internal static Run EvergreenGlyph(double fontSize = 11) =>
        new(TaskMenuIcons.Evergreen + " ")
        {
            Foreground = EvergreenInk, FontFamily = FloatingBar.IconFont, FontSize = fontSize,
            FontWeight = FontWeights.Normal, FontStyle = FontStyles.Normal,
            ToolTip = EvergreenMarkTip,
        };

    /// <summary>The evergreen glyph's tooltip on a list line (EvergreenGlyph).</summary>
    internal const string EvergreenMarkTip = "Evergreen: this task is never done; close it from its menu";

    // The title: two rows at most, ending in "…" when it needs more (the task's page, a click away, shows it whole).
    /// <summary>
    /// The names of a task's other people as its line's title opens with them (Deskbar task 6808d744, TaskPeople.Label):
    /// in the others rose (InboxMarks.OthersRose, the colour the with-others mark tile wears), semi-bold and upright, then
    /// a dot before the title. The panel's line and the floating bar's both use it.
    /// </summary>
    internal static Run PeopleRun(string label) =>
        new($"{label} · ") { Foreground = InboxLook.OthersRose, FontWeight = FontWeights.SemiBold, FontStyle = FontStyles.Normal };

    TextBlock InboxTitle(TaskRowView row, bool needsYou)
    {
        var title = new TextBlock
        {
            Tag = TitleTag,
            FontSize = 13,
            Foreground = InboxLook.Ink,
            FontWeight = needsYou || row.Important ? FontWeights.Bold : FontWeights.Medium,
            FontStyle = row.Urgent ? FontStyles.Italic : FontStyles.Normal,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            LineHeight = 17,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            MaxHeight = 34,
            // Struck through in the undo window and on a closed task (task 36e8f75c). A Done task is not: it waits on
            // Petre to close it, in the Waiting on you block.
            TextDecorations = row.Closing || row.Status == TaskStatus.Closed ? TextDecorations.Strikethrough : null,
            VerticalAlignment = VerticalAlignment.Top,
        };
        // A priority task (Deskbar task 861bbb5a): a small orange arrow first (PriorityArrow).
        if (row.Priority) title.Inlines.Add(PriorityArrow());
        // An evergreen task (Deskbar task 81c9650c): the green Sync glyph next (EvergreenGlyph).
        if (row.Evergreen) title.Inlines.Add(EvergreenGlyph());
        if (row.Nested || row.ParentTitle is not null)
            title.Inlines.Add(new Run(row.Nested ? "↳ " : $"↳ {row.ParentTitle} › ") { Foreground = InboxLook.Ink3, FontWeight = FontWeights.Normal, FontStyle = FontStyles.Normal });
        // Who the other people are (Deskbar task 6808d744): their names in rose, the with-others colour, before the title.
        if (row.PeopleLabel.Length > 0) title.Inlines.Add(PeopleRun(row.PeopleLabel));
        title.Inlines.Add(new Run(row.Title.ReplaceLineEndings(" ")));
        return title;
    }

    /// <summary>The automation name of a line's server chip (Deskbar task 5602b339), for the tests.</summary>
    internal const string HostChipName = "Tasks on this server";

    // THE SERVER CHIP (Deskbar task 5602b339; Petre picked option B of https://claude.ai/artifact/WaWndkBnxZM7Jq1dBwm4fx,
    // the machine's name in an outlined pill, and "when i click on it, filter the tasks running on it"). A task whose live
    // session runs on a paired server says so with that server's machine name, left of the workspace chip, and a click lists
    // only the tasks running there (TasksBoard.ShowOnServer). The two chips go to KeepChipClearOfButtons as one element,
    // so the hover buttons push both alike. A line with no hosted session gets the workspace chip alone, unchanged.
    // `ignoredWhen`: the server chip's click guard, the line's own (LineGuard).
    UIElement WithHostChip(TaskRowView row, UIElement place, Func<bool> ignoredWhen)
    {
        if (row.Host.HasNoValue || row.HostMachine is not { } machine) return place;
        var pair = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        pair.Children.Add(HostChip(row.Host.Value, machine, row.Closing, new Thickness(8, 0, 0, 0), ignoredWhen: ignoredWhen));
        pair.Children.Add(place);
        return pair;
    }

    // One server chip: the machine's name in a pill, so it never reads as a workspace (those carry a colour dot). Shared by
    // the Inbox line, the page's session lines (SessionLine) and the page's header (PageTop).
    // BRIGHT (Deskbar task f5789254, "bright, everywhere"): a live chip is cyan on a cyan tint (InboxLook.ServerCyan), so the
    // machine a session runs on stands out on every line; a quiet one (an ended session, a line in its undo window) keeps
    // the grey outline, because it runs nowhere now. fontSize: 11 on lines, the page's header passes its state words' 12.
    // `ignoredWhen`: the click guard, the whole list's (ClickIgnored) unless a line passes its own (LineGuard).
    internal FrameworkElement HostChip(Guid host, string machine, bool quiet, Thickness margin, double fontSize = 11, Func<bool>? ignoredWhen = null)
    {
        var name = Text(machine, fontSize, quiet ? InboxLook.Ink2 : InboxLook.ServerCyan);
        var tip = $"Runs on {machine}. Click to list only the tasks running there.";
        var edge = quiet ? InboxLook.StrongLine : InboxLook.ServerCyan;
        var fill = quiet ? Brushes.Transparent : InboxLook.ServerFill;
        if (quiet || Actions?.ShowOnServer is null)
            return new Border
            {
                Child = name, Padding = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1),
                BorderBrush = edge, Background = fill, Margin = margin, VerticalAlignment = VerticalAlignment.Center, ToolTip = $"Runs on {machine}",
            };
        var chip = InboxButton(name, HostChipName, () => Actions?.ShowOnServer?.Invoke(host), new Thickness(6, 0, 6, 0),
            fill, 9, edge, ignoredWhen ?? ClickIgnored);
        chip.Margin = margin;
        chip.VerticalAlignment = VerticalAlignment.Center;
        chip.ToolTip = tip;
        return chip;
    }

    // The workspace chip: the full name and a dot in its colour, in a quiet pill; a click opens the move menu.
    // `ignoredWhen`: its click guard, the whole list's (ClickIgnored) on a page, the line's own (LineGuard) on a line.
    UIElement InboxChip(TaskRowView row, Func<bool>? ignoredWhen = null)
    {
        var named = row.Place.Workspace.HasValue;
        var pill = new StackPanel { Orientation = Orientation.Horizontal };
        if (named)
            pill.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 7, Height = 7, Fill = row.Place.Colour ?? InboxLook.Ink3, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center,
            });
        // A task a sort-out session is filing says "sorting out" (its Place, TasksBoard.RowOf) rather than "no workspace".
        pill.Children.Add(Text(named || row.Place.SortOut ? row.Place.Name : "no workspace", 12, named ? InboxLook.Ink2 : InboxLook.Ink3));
        // The chip sits on the row of text under the title (InboxLineOf), centred on it. Its pill has no vertical padding,
        // so it is about as tall as that text (18 DIP against 17.6) and never reaches up over the title's descenders.
        if (row.Closing)
            return new Border { Child = pill, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Button? chip = null;
        chip = InboxButton(pill, PlaceChipName, () => OpenMoveMenu(row.Id, row.Place.Workspace, chip), new Thickness(7, 0, 8, 0),
            InboxLook.Surface, 10, InboxLook.StrongLine, ignoredWhen ?? ClickIgnored);
        chip.Margin = new Thickness(8, 0, 0, 0);
        chip.VerticalAlignment = VerticalAlignment.Center;
        chip.ToolTip = $"{row.Place.Name}: move it to another workspace";
        return chip;
    }

    // The one line of text under the title, or nothing when the task has nothing to say.
    FrameworkElement? InboxText(TaskRowView row, InboxLine line)
    {
        var words = row.Detail.Length > 0 ? FloatingBar.FirstLine(TaskViews.PlainInline(row.Detail)) : TaskViews.PlainFirstLine(row.Description);
        // WAITING FOR HIS DEPLOY (task 1565789d, DeployWait): the state goes in front of the session's hand-over, so the line
        // reads "Merged, built · waiting for your deploy · Redeploy the portal stack…" rather than as a question.
        if (line.Mark == InboxMark.WaitsForDeploy)
            words = DeployWait.Words(row.DeployBuilt is { } built ? Maybe.From(built) : Maybe<bool>.None) + (words.Length > 0 ? " · " + words : "");
        // ITS SESSION CANNOT CHECK THE DEPLOY (task 485ba96b, DeliveryStage.Unchecked): the line says so and why ("Can't
        // check the deploy: no access to the Portainer logs on contabo1"), in place of the status line, which the page
        // still shows. Petre asked that the task state what the session lacks, and this is where a line states things.
        if (line.Mark == InboxMark.DeployUnchecked && row.Delivery.Unchecked)
            words = FloatingBar.FirstLine(row.Delivery.Note);
        // WHY IT WILL NOT CLOSE, ON THE LINE (task acd0897e; Petre, on a finished parent: "i can't close this and there's no
        // reason why"). A line held from its close (HeldFromClose) starts with the refusal's words, in the problem line's
        // orange, ahead of its status line, which still follows after a dot: the reason was only the tile's tooltip.
        // An evergreen line is held too, but says nothing here: nothing is wrong with it, and its status line is what counts.
        var held = HeldFromClose(row, line) && row.CloseHeldBy > 0 ? TaskViews.CloseSubtasksFirst(row.CloseHeldBy) : "";
        // THE MERGE THAT TURNS A RED MAIN GREEN (Deskbar task ac76f81c, RedMainFixes): under Fixes red main the line leads
        // with "Fixes red main · 3 tasks wait", in the same orange and weight as the refusal above, so the merge that
        // unblocks the others reads apart from the ordinary ones at a glance. Only on a merge ask: the same task asking a
        // plain question is not a merge to make first. Asked of the mark, not the section: a subtask drawn under its parent,
        // or a pinned task, keeps its block's section but is still the merge the bar's "to merge" button names (review).
        if (line.Mark == InboxMark.ReadyToMerge && row.RedMainFix is { } fix) held = held.Length > 0 ? $"{fix} · {held}" : fix;
        // A PULL REQUEST RED WITH MAIN (Deskbar-reports #169, RedMainWaits): its line leads with "Red with main · fix
        // Deskbar #1994 waits for your merge" in the same orange, whatever its mark, so a red pull request whose session
        // rightly leaves main's failure to the task fixing it does not read as a session that ignored its CI.
        if (row.RedWithMain is { } redWithMain) held = held.Length > 0 ? $"{redWithMain.Words} · {held}" : redWithMain.Words;
        if (words.Length == 0 && held.Length == 0) return null;
        var text = new TextBlock
        {
            Tag = InboxTextTag,
            FontSize = 12,
            Foreground = InboxLook.Ink2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // Plain Text unless there is a refusal to colour: a TextBlock built from runs read back an empty Text in the tests
        // (measured, on a line not yet laid out), and the tests read Text. The refused line's whole words are its
        // automation name, which a screen reader and the tests read instead.
        if (held.Length == 0) text.Text = words;
        else
        {
            text.Inlines.Add(new Run(held) { Foreground = ProblemInk, FontWeight = FontWeights.SemiBold });
            if (words.Length > 0) text.Inlines.Add(new Run(" · " + words));
            AutomationProperties.SetName(text, words.Length > 0 ? $"{held} · {words}" : held);
        }
        if (line.Mark != InboxMark.Working) return new Border { Child = text, Margin = new Thickness(0, 1, 0, 0) };
        // Three dots in front while Claude is working (the mockup's .dots), still: a moving thing in a list read all day
        // pulls the eye away from what needs it.
        var dots = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        Enumerable.Range(0, 3).ToList().ForEach(i => dots.Children.Add(new System.Windows.Shapes.Ellipse
        {
            Width = 5, Height = 5, Fill = InboxLook.Blue, Opacity = 0.45 + 0.25 * i, Margin = new Thickness(i == 0 ? 0 : 3, 0, 0, 0),
        }));
        var dock = new DockPanel { Margin = new Thickness(0, 1, 0, 0) };
        DockPanel.SetDock(dots, Dock.Left);
        dock.Children.Add(dots);
        dock.Children.Add(text);
        return dock;
    }

    // THE MARK'S SQUARE (task 74062a9a, "make it a bit more compact", Petre's pick B of the mockup
    // docs/superpowers/mockups/2026-12-13-compact-task-list.html): 28 DIP, down from 36, with the line's padding 5 above and
    // below instead of 8 and the title and text a half point smaller, so a line is about a fifth shorter. The tile, its
    // close or recheck button and the grid's first column all take this one size.
    internal const double MarkSize = 28;

    internal const string LineSubtasksTag = "inbox-line-subtasks";
    internal const string LineSubtaskLinkTag = "inbox-line-subtask";
    internal const string LineSubtasksMoreTag = "inbox-line-subtasks-more";
    internal const string LineSubtasksClosedTag = "inbox-line-subtasks-closed";

    // How many subtasks a line lists before "+N more": the list is part of a line read among dozens, so it stays short.
    // The page's header lists every one (SubtaskShelfOnPage), one click away.
    internal const int LineShelfCap = 5;

    // A PARENT'S SUBTASKS UNDER ITS LINE (task acd0897e, Petre's pick B; he had a finished parent under Finished that would
    // not close: "parents should show me all children, in different statuses. i can't close this and there's no reason
    // why"). A subtask that is working, idle or asking keeps its own line in its own block (TaskViews.NestsUnder), so
    // nothing under a parent in another block showed what held it. Now the parent's line lists them all, as its page's
    // header does (SubtaskShelfOnPage, whose links this reuses):
    //   * a caption, "N SUBTASKS · M OPEN" ("M OPEN" only when some are closed);
    //   * each open subtask a "[mark] title" link in board order, the closed ones one "N closed" link after them (task 74062a9a)
    //     (TaskBoard.ChildrenOf's order, through TaskRowView.PageSubtasks); a click opens the subtask's page;
    //   * past LineShelfCap of them, "+N more", which opens the parent's page, where all are listed.
    // The subtasks keep their own lines where they are: this is a list on the parent, not a move. A nested line (a
    // subtask) has no subtasks of its own, subtasks being one level deep. Null for a line without subtasks.
    //
    // ONE SUBTASK IS ENOUGH (task 1e2cae2b, Petre, on a parent whose one subtask showed twice, as "SUBTASK" in this list
    // and again as the "↳" line right below it: "one subtask is enough, you choose which one"). The list was made for
    // subtasks with no line near the parent, the ones working, idle or asking in another block; a subtask drawn right
    // under its parent (TaskViews.UnderParents, InboxLine.Nested) is already on screen. So the list leaves out the ones in
    // drawnBelow and keeps the "↳" line, which has the buttons, the status line and the menu a bare link lacks (task
    // 249a1e8a: "they are regular tasks"). The same rule the List's thread keeps (task 0eb943d8, TaskViews.DrawnUnderParents).
    // The caption still counts every subtask, open ones included, so it agrees with "Close its N open subtasks first":
    // the ones not listed are the lines right below. With every subtask drawn below, there is no list at all.
    FrameworkElement? SubtaskShelfOnLine(TaskRowView row, IReadOnlySet<Guid> drawnBelow)
    {
        var family = row.PageSubtasks;
        var listed = family.Where(s => !drawnBelow.Contains(s.Id)).ToArray();
        // CLOSED SUBTASKS FOLD INTO ONE LINE (task 74062a9a, "make it a bit more compact", Petre's pick B of the mockup
        // docs/superpowers/mockups/2026-12-13-compact-task-list.html): a parent with five closed subtasks spent five struck-
        // through lines on what needs nothing more. The open ones keep a link each, as before; the closed ones become one
        // "N closed" link that opens the parent's page, where every subtask is listed (SubtaskShelfOnPage).
        var subtasks = listed.Where(s => s.Status != TaskStatus.Closed).ToArray();
        var closedCount = listed.Length - subtasks.Length;
        // Not on a closed parent's line either: its row carries the list only while its thread is open (PageSubtasks), and a
        // closed task has nothing left to wait for.
        if (listed.Length == 0 || row.Nested || row.Status == TaskStatus.Closed) return null;
        var block = new StackPanel { Tag = LineSubtasksTag, Margin = new Thickness(0, 4, 0, 0) };
        AutomationProperties.SetName(block, "Subtasks");
        var open = row.OpenSubtasks.Count;
        var caption = family.Count == 1 ? "SUBTASK" : $"{family.Count} SUBTASKS";
        block.Children.Add(Text(open == family.Count ? caption : $"{caption} · {open} OPEN", 10.5, InboxLook.Ink3,
            FontWeights.SemiBold, new Thickness(4, 0, 0, 1)));
        subtasks.Take(LineShelfCap).ToList().ForEach(sub =>
        {
            var link = OpenSubtaskLink(sub, () => OpenInboxPage(sub.Id));
            link.Tag = LineSubtaskLinkTag;
            block.Children.Add(link);
        });
        if (subtasks.Length > LineShelfCap)
        {
            var more = InboxButton(Text($"+{subtasks.Length - LineShelfCap} more", 12, InboxLook.Ink3), $"All {family.Count} subtasks",
                () => OpenInboxPage(row.Id), new Thickness(4, 1, 6, 1), Brushes.Transparent, 6, ignoredWhen: ClickIgnored);
            more.Template = (ControlTemplate)FindResource("LinkButton");
            more.Tag = LineSubtasksMoreTag;
            more.HorizontalAlignment = HorizontalAlignment.Stretch;
            more.HorizontalContentAlignment = HorizontalAlignment.Left;
            more.ToolTip = "Open the task: its page lists every subtask";
            block.Children.Add(more);
        }
        if (closedCount > 0)
        {
            var closed = InboxButton(Text($"{closedCount} closed", 12, InboxLook.Ink3), $"{closedCount} closed subtask{(closedCount == 1 ? "" : "s")}",
                () => OpenInboxPage(row.Id), new Thickness(4, 1, 6, 1), Brushes.Transparent, 6, ignoredWhen: ClickIgnored);
            closed.Template = (ControlTemplate)FindResource("LinkButton");
            closed.Tag = LineSubtasksClosedTag;
            closed.HorizontalAlignment = HorizontalAlignment.Stretch;
            closed.HorizontalContentAlignment = HorizontalAlignment.Left;
            closed.ToolTip = "Open the task: its page lists every subtask, closed ones too";
            block.Children.Add(closed);
        }
        return block;
    }

    // The small marks under the time: important, urgent, a pull request, subtasks, a link, comments.
    static StackPanel SmallMarks(TaskRowView row, InboxLine line)
    {
        // 3 DIP under the time (5 before Deskbar task ab38177a): with the cost now beside the time, time row and marks row
        // together come to the title-and-text middle's height, so the right column no longer makes the line taller.
        var marks = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 3, 0, 0), MinHeight = 13 };
        void Add(string icon, string tip, int? count = null)
        {
            var part = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(marks.Children.Count == 0 ? 0 : 6, 0, 0, 0), ToolTip = tip, Background = Brushes.Transparent };
            part.Children.Add(InboxMarks.Icon(icon, 13, InboxLook.Ink3));
            if (count is { } n) part.Children.Add(Text($"{n}", 12, InboxLook.Ink3, FontWeights.Normal, new Thickness(3, -2, 0, -2)));
            AutomationProperties.SetName(part, tip);
            marks.Children.Add(part);
        }
        if (row.Important) Add("flag", "Important");
        if (row.Urgent) Add("bolt", "Urgent");
        if (row.PullRequests.Count > 0) Add("pr", row.PullRequests.Count == 1 ? "A pull request" : $"{row.PullRequests.Count} pull requests");
        if (row.SubtaskCount > 0) Add("list", TaskViews.SubtaskCountText(row.SubtaskCount), row.SubtaskCount);
        if (line.Linked) Add("link", "Linked to another task");
        if (row.CommentCount > 0) Add("comment", row.CommentCount == 1 ? "1 comment" : $"{row.CommentCount} comments", row.CommentCount);
        return marks;
    }

    // The buttons over the line's right end while the pointer is on it or it is selected (spec, "A line"): each calls
    // what the List's line or its menu calls.
    //
    // EACH TAKES THE LINE'S OWN CLICK GUARD (LineGuard, Deskbar task 1e599374; Petre: "clicking the pin button does nothing,
    // i think other do nothing too. clicking in general on tasks is flaky"). They took the whole list's guard
    // (ClickIgnored), which drops a click for half a second after ANY line on show moved. With sessions at work some line
    // moves every few seconds, so Pin, Snooze, Close and the rest lost clicks on a line that had not moved at all, with no
    // trace line to show it. The line's own click had the same fault and was moved to its own guard (LineClickIgnored,
    // task 929c1ed3); the buttons sit on the same line, so they move only when it does and take the same guard.
    FrameworkElement LineButtonsOf(TaskRowView row)
    {
        var strip = new StackPanel { Orientation = Orientation.Horizontal };
        var open = row.Status != TaskStatus.Closed && !row.Closing;
        var guard = LineGuard(row.Id);
        void Add(string icon, string name, Action<Button> press, string tip)
        {
            Button? button = null;
            button = GlyphButton(icon, name, () => press(button!), tip, size: 26, ignoredWhen: guard);
            strip.Children.Add(button);
        }
        if (OpensClaude(row)) Add("terminal", OpenClaudeText, _ => Actions?.Go(row.Id), "Go to this task's Claude session, resuming it first if it has ended");
        else if (open && StartsClaude(row) && Actions?.StartClaude is { } start)
            Add("play", StartClaudeText, _ => start(row.Id), "Start a background Claude session on this task");
        // The Stop button (task e58a63c4) right after the Claude button, while Claude is working on the task in the background.
        if (StopsClaude(row)) Add("stop", StopClaudeText, _ => Actions?.StopClaude?.Invoke(row.Id), StopClaudeTip);
        if (ReevaluatesOnLine(row)) Add("refresh", ReevaluateText, _ => Actions?.Reevaluate?.Invoke(row.Id), ReevaluateTip);
        if (open && Actions?.OpenWindow is { } openWindow)
            Add("open", OpenInWindowText, _ => openWindow(row.Id), "Read and edit the whole task in a window of its own");
        // Open in a new workspace (Deskbar task fdbc8832) right after its sibling, as on a List line's strip.
        if (open && Actions?.OpenInNewWorkspace is { } inNewWorkspace)
            Add("newWorkspace", OpenInNewWorkspaceText, _ => inNewWorkspace(row.Id), OpenInNewWorkspaceTip);
        // Own workspace (Deskbar task 683b662c, TasksBoard.MakeOwnWorkspace) after it, as on the bar line's menu.
        if (open && Actions?.MakeOwnWorkspace is { } own)
            Add("ownWorkspace", Core.Tasks.OwnWorkspace.MenuText, _ => own(row.Id),
                "Gather this task's windows in a workspace of its own, below its workspace, until the task closes");
        // Pin to top, or Unpin on a pinned task (task d1c64e12, Petre on a screenshot of these buttons: "add pin button
        // here"). It was only in the "⋯" menu and on the page's header (TasksWindow.PageButtons.cs), so pinning a task from
        // the list took the menu. Same rule as the header: a closed task keeps Unpin so a pin left from before it closed
        // can come off, but is not offered Pin; a line in its undo window has neither. It stands right before Snooze, so
        // the line ends Pin, Snooze, Close, "⋯", the order the page's header has them in.
        if (Actions?.PinOnTop is { } pin && !row.Closing && (row.PinnedOnTop || open))
            Add(row.PinnedOnTop ? "unpin" : "pin",
                row.PinnedOnTop ? UnpinText : PinToTopText,
                _ => pin(row.Id, !row.PinnedOnTop),
                row.PinnedOnTop ? "Unpin: take it out of the Pinned section" : "Pin to top: keep it above every Inbox tab's lines");
        if (open && Actions?.Snooze is not null) Add("snooze", "Snooze", b => OpenSnoozeMenu(row.Id, b), "Hide it for a while");
        // No Close while a subtask is open (task d73038e1): the board would refuse it, so the button is not offered.
        // Nor on an evergreen task (Deskbar task 8e5b3ab2): it is closed from its menu only.
        if (open && row.CloseHeldBy == 0 && !row.Evergreen) Add("checked", CloseTaskText, _ => Actions?.Close(row.Id), TaskViews.TickTip(row.Claudes, row.CloseHeldBy, row.ClaudeWorking, carriesDone: row.SubtaskCount > 0));
        if (!row.Closing)
        {
            Add("more", "More", _ => OpenMenuFor(row.Id), "Edit, status, move, delete");
            menuButtons[row.Id] = (Button)strip.Children[^1];
        }
        return new Border
        {
            Tag = InboxButtonsTag,
            Child = strip,
            Background = InboxLook.RaisedHot,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -4, -4, 0),
            Visibility = Picked(row.Id) ? Visibility.Visible : Visibility.Hidden,
        };
    }

    // THE BUTTONS NEVER COVER THE CHIP, AND THE TITLE NEVER MOVES FOR THEM (task 9966ab91, then task a5d67887). The buttons
    // are drawn over the line's right end. The chip once ended the title's first row there, so the hover that brought the
    // buttons out hid it; the first fix narrowed the whole middle column while they showed, which kept the chip in sight
    // but made the title wrap anew on every hover (Petre: "hovering over the task wraps text, shouldn't. put the chip on
    // the next line so it's not covered by that overlay"). So the chip now ends the line UNDER the title (InboxLineOf),
    // and nothing here touches the title.
    //
    // The buttons are about 30 DIP tall from just above the line's top, so they reach down into the second row only when
    // the title is one row: a two-row title puts the chip below them, and the hover then changes nothing at all. When
    // they do reach the chip's row, that row alone (the one line of text and the chip) ends a small gap before them: the
    // text, which never wraps, ends in "…" sooner, and the chip sits just left of the buttons and keeps its move menu.
    // Nothing changes height, so the lines below never move under the pointer. On a panel so narrow that the buttons are
    // wider than the whole row, the chip stops at the row's left edge and the buttons overlap it, as before.
    //
    // It is run (the Action returned) wherever the buttons' visibility is set: the pointer entering and leaving the line,
    // and the selection (PaintInboxSelection). It is not hung on IsVisibleChanged, because a visibility set while the panel
    // is hidden raises nothing there, and the line would stay narrowed with its buttons gone. It also follows the sizes of
    // the buttons, the chip, the middle column and the line, since all are known only after layout, and the title's height
    // (one row or two) decides whether the buttons reach the chip at all.
    static Action KeepChipClearOfButtons(Grid grid, FrameworkElement middle, FrameworkElement chipRow, FrameworkElement chip, FrameworkElement buttons)
    {
        var rest = chipRow.Margin;
        void Fit()
        {
            // Not laid out yet (no size): nothing to measure, so the row goes back to its own width.
            var shown = buttons.Visibility == Visibility.Visible && buttons.ActualWidth > 0 && chip.ActualHeight > 0 && middle.ActualWidth > 0;
            var needed = 0.0;
            if (shown)
            {
                var buttonsTopLeft = buttons.TranslatePoint(new Point(0, 0), grid);
                // The chip's top edge: a pill that only grazes the buttons' bottom still counts as under them.
                var chipTop = chip.TranslatePoint(new Point(0, 0), grid).Y;
                if (chipTop < buttonsTopLeft.Y + buttons.ActualHeight)
                {
                    // The middle column's right edge, which the row reaches with no room taken, against the buttons' left
                    // edge less 6 DIP of air. The middle's own width never changes here, so this cannot feed back on itself.
                    var middleRight = middle.TranslatePoint(new Point(middle.ActualWidth, 0), grid).X;
                    var wanted = Math.Max(0, middleRight - (buttonsTopLeft.X - 6));
                    needed = Math.Min(wanted, Math.Max(0, middle.ActualWidth - chip.ActualWidth - chip.Margin.Left));
                }
            }
            var margin = new Thickness(rest.Left, rest.Top, rest.Right + needed, rest.Bottom);
            if (chipRow.Margin != margin) chipRow.Margin = margin;
        }
        buttons.SizeChanged += (_, _) => Fit();
        chip.SizeChanged += (_, _) => Fit();
        middle.SizeChanged += (_, _) => Fit();
        grid.SizeChanged += (_, _) => Fit();
        return Fit;
    }

    // A TASK JUST ADDED FROM THE PANEL (the tester's L1; TasksBoard.ShowAdded calls Glow, then ScrollToSelected). In the
    // List its line is picked, glows and is scrolled to; in the Inbox it may be in another tab than the one on show, so:
    //   - no page open: the tab that holds it comes on show, and its line glows (TaskGlow, on the Inbox's selected fill)
    //     and is brought into view, once it is drawn: a redraw held by a press in flight (MustWait) draws it later, and
    //     the glow waits for that draw (inboxGlowPending);
    //   - a page open (a subtask added from the page's thread): the page and the tab stay as they are.
    // The ScrollToSelected that follows is no explicit "show this task", so it opens no page (inboxJustAdded). A task
    // added from the bar's box or by a session does not come through here, and changes nothing in the panel's tab.
    // FOLLOWED INTO ITS NEXT TAB, ONCE (the owner's ask): "Add and start Claude" adds the note, and Claude starts on it a
    // moment later, which moves its line from Notes to Claude; Start Claude pressed later on the same line does the same.
    // So the task just added stays followed (inboxFollowed), and the first draw that finds it in another tab than the one
    // on show switches there, and its line glows again (FollowAddedTask). No timer and no hook in the new-task window: it is read
    // from the view on each draw. The follow ends, with no switch, as soon as the user takes over: a tab button, a page,
    // a search or a filter (the filters as they were when it was added), the selection moving to another task, the task
    // leaving the view, or another view.
    Guid? inboxGlowPending;
    Guid? inboxJustAdded;
    Guid? inboxFollowed;
    string inboxFollowedFilters = "";

    // What the follow keeps an eye on: a change in any of these is the user taking over.
    static string FollowFilters(TasksView view) =>
        $"{view.FiltersOn}|{view.Where}|{view.Search}|{string.Join(",", view.Filters.Where(f => f.On).Select(f => f.Filter))}|{view.ClaudeFilter}|{view.WaitingForMerge}|{view.People.FirstOrDefault(p => p.On)?.Login}";

    // DrawInbox, before it picks the tab's lines: the followed task's tab, once it is no longer the tab on show.
    void FollowAddedTask(TasksView view, InboxView inbox)
    {
        if (inboxFollowed is not { } id) return;
        if (inboxPage is not null || !inbox.Tabbed || selectedId.HasNoValue || selectedId.Value != id
            || FollowFilters(view) != inboxFollowedFilters || inbox.TabToShow(id, inboxTab) is not { HasValue: true } tab)
        {
            inboxFollowed = null;
            return;
        }
        hostedOnly = false; // a follow to a line of his own ends the hosted filter (task 9f4dc9a5), or that line stays hidden
        if (tab.Value == inboxTab) return;
        var was = inboxTab;
        inboxTab = tab.Value;
        TabMovedFrom(was);
        inboxGlowPending = id;
        inboxFollowed = null;
    }

    // Glow's Inbox half: whether the Inbox answered for it.
    bool InboxGlow(Guid id)
    {
        if (latest?.Inbox is not { } inbox) return false;
        inboxJustAdded = id;
        if (inboxPage is not null || managerPage) return true;
        hostedOnly = false; // a follow to a line of his own ends the hosted filter (task 9f4dc9a5), or that line stays hidden
        // TabToShow: on All the line is on show already, so All stays (it holds the line in every tab it moves to).
        if (inbox.Tabbed && inbox.TabToShow(id, inboxTab) is { HasValue: true } tab)
        {
            var was = inboxTab;
            inboxTab = tab.Value;
            TabMovedFrom(was);
        }
        inboxFollowed = id;
        inboxFollowedFilters = FollowFilters(latest);
        inboxGlowPending = id;
        RedrawInbox();
        ApplyInboxGlow();
        return true;
    }

    // The pending glow, on its line once the line is drawn (DrawInbox calls this too).
    void ApplyInboxGlow()
    {
        if (inboxGlowPending is not { } id || !inboxLines.TryGetValue(id, out var line)) return;
        inboxGlowPending = null;
        line.Line.Background = TaskGlow.Fading(InboxLook.Raised);
        line.Line.BringIntoView();
    }

    /// <summary>For the tests: whether an Inbox line glows.</summary>
    internal bool InboxGlowing(Guid id) => inboxLines.TryGetValue(id, out var line) && TaskGlow.IsGlow(line.Line.Background);

    // The selection drawn in place (PaintSelection calls this): the selected line lighter, its square lighter still, its
    // buttons out.
    void PaintInboxSelection() =>
        inboxLines.ToList().ForEach(pair =>
        {
            var picked = Picked(pair.Key);
            pair.Value.Line.Background = picked ? InboxLook.Raised : Brushes.Transparent;
            pair.Value.Tile.Background = picked ? InboxLook.RaisedHot : InboxLook.Raised;
            pair.Value.Buttons.Visibility = picked || pair.Value.Line.IsMouseOver ? Visibility.Visible : Visibility.Hidden;
            pair.Value.Fit();
        });

    // Each line's time, once a minute (RefreshAges calls this).
    void RefreshInboxTimes(DateTimeOffset now)
    {
        inboxTimes.Values.ToList().ForEach(time => time.Text.Text = TaskAge.Format(now - time.Since));
        // The project lines' items (TasksWindow.Projects.cs, Deskbar task e72c3610).
        // The brightness too, so an item crossing a day brightens without a redraw (review finding).
        projectTimes.ForEach(time =>
        {
            var old = InboxProjects.IsOld(time.Since, now);
            time.Text.Text = TaskAge.Format(now - time.Since);
            time.Text.Foreground = old ? InboxLook.Ink : InboxLook.Ink3;
            time.Text.FontWeight = old ? FontWeights.SemiBold : FontWeights.Normal;
        });
    }

    /// <summary>For the tests: the time an Inbox line shows.</summary>
    internal string InboxTimeOf(Guid id) => inboxTimes.TryGetValue(id, out var time) ? time.Text.Text : "";

    /// <summary>For the tests: an Inbox line on show.</summary>
    internal Button? InboxLineButton(Guid id) => inboxLines.TryGetValue(id, out var line) ? line.Line : null;
}
