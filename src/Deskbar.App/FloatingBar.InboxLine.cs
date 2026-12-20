using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE BAR'S TASK LINES IN THE INBOX LOOK (Deskbar task 740a2231, slice 2; the plan is the workspace's
// notes\tasks-inbox-bar-plan.md; the look is the picked mockup's bar strip, notes\mockups\2026-11-26-tasks-redesign-round2).
// While the tasks panel shows its Inbox (TasksPanelState.Inbox, the same switch), the bar draws its task lines the way the
// panel's Inbox does, and the old way otherwise. ONLY THE DRAWING CHANGES: what the bar lists, in what order, how many,
// the Waiting on you fold, the click guard, the press and drag, the menu, the click and double-click, the tooltip and the
// Undo all stay FloatingBar.TaskList.cs's. A line's Button is built there as always; only its content is this file's
// (TaskLineButton's one-line hook), and it keeps the content's role: the Border the selection and the glow paint.
//
// A line, top to bottom in its text column, with the state mark at its left:
//   the caption   on the first line of the Waiting on you block only: "NEEDS YOU" and how many lines the block holds,
//                 folded ones included. Inside that line rather than a line of its own, because the lines' panel holds
//                 only line buttons and the slot count, the fold's place and "+N more" all read it. A press on the
//                 caption is not a click on the task;
//   the title     up to two rows, ending in "…"; semibold on a Claude task, normal on a plain note; bold when important,
//                 italic when urgent (Ruling 59); "↳" before a subtask and "· N subtasks" after a parent;
//                 NO SECOND LINE (the owner, 2026-11-27, after using it: it added nothing and the bar has little room).
//                 A question or a status line is in the line's tooltip, in full, with the title;
//   the chip      the workspace's name with a dot in its colour, at the right end of the title's FIRST row, trimmed to
//                 a cap (task 891caa7c, "make denser, compact": the owner picked one row per task over the chip's own
//                 row under the title); a click opens the move menu as today's chip does. A task on no workspace has no
//                 chip.
// The mark is the panel's (InboxMarks): amber only for a line that asks or went quiet. No fill behind a line but the
// bar's hover and the selection. The text is the bar's own sizes (Text), so the text-size setting keeps working.
//
// COLOURS ON THE BAR. The bar keeps its own surface (BarSurface, #1B1C21), lighter than the panel's, and its hover
// washes a line with 12% white. The third grey of the Inbox look reads at only 3.8 to 1 on that hover, so the bar's
// lines use the first two inks and amber alone (every pair at 4.5 to 1 or better, FloatingBarTaskListTests).
public partial class FloatingBar
{
    // The switch: the tasks panel's Inbox view, as it saves it. No panel state yet is the Inbox, the default since task
    // 43a11881 (AppState.TasksInbox).
    bool InboxBarOn => manager.State.TasksInbox;

    // The selected line's fill in the Inbox look (the mockup's .bi.on); the old look keeps its own.
    static readonly Brush InboxBarSelectedFill = Frozen(0xFF, 0x27, 0x2C, 0x36);

    // What the selection and the glow paint on a line's content, in the look on show (PaintTaskSelection, GlowTaskLine).
    Brush SelectedLineFill => InboxBarOn ? InboxBarSelectedFill : TaskSelectedFill;

    // A line's fill, selected or not: the same for every line, a server line's included (task 01a5a5b8 took the server's
    // wash away and gave it a ring instead, LineEdgeOf). One place for the build, the selection's paint and the glow.
    Brush LineFillOf(bool selected) => selected ? SelectedLineFill : Brushes.Transparent;

    // Whether a line wears the server's ring (Deskbar task 01a5a5b8): in the Inbox look, a task whose session runs on a
    // paired server. The old look has no ring; its frame's edge is the selection's 2 DIP bar on the left.
    // A task other people are involved in (Deskbar task f196b3b9) wore a rose ring here too, until Petre said "don't like
    // that ring" (Deskbar task 479d40e9): it now wears only the server's cyan when it runs on one. The bar draws no other
    // with-others cue (the rose tile edge and person mark are the panel's, TasksWindow.InboxLine.cs), so here such a line
    // looks like any other; TaskLine.WithOthers stays for the shape key in case a cue comes back.
    bool WearsRing(TaskLine line) => InboxBarOn && line.Host.HasValue;

    // A line's edge, selected or not. A server line keeps its cyan ring whether or not it is selected, so the selection
    // says itself by the fill alone there, as it does on every Inbox line (whose edge has no width and never shows). The
    // old look's edge is the selection's blue bar. One place for the build and the selection's paint, so they agree.
    Brush LineEdgeOf(TaskLine line, bool selected) =>
        WearsRing(line) ? InboxLook.ServerRing : selected ? TaskPickedEdge : Brushes.Transparent;

    internal const string InboxBarLineTag = "inbox-bar-line";
    internal const string InboxBarCaptionTag = "inbox-bar-caption";
    internal const string InboxBarMarkTag = "inbox-bar-mark";

    // What a line's height follows in the Inbox look, beyond today's key (HeightKeyOf): the look itself, and whether it
    // carries the caption among `lines`, the list it is weighed or drawn in. Only whether: the caption is one row whatever
    // its number. The list is the caller's, never the last paint's, or the fold decision would weigh a list under the keys
    // another list gave its lines (Deskbar task b9c159ef, see KindsToFoldNow's WHY IT SETTLES).
    string InboxBarHeightKey(TaskLine line, IReadOnlyList<TaskLine> lines) => InboxBarOn ? $"|inbox|{CarriesCaption(line, lines)}" : "";

    /// <summary>
    /// Whether Deskbar reads Claude's activity now (the App's ClaudeTaskActions.KnowsActivity, task ff885580): only then is
    /// a "Waits to start/resume" line kept current, so only then does a usage reason on one give the limit's mark, as on
    /// the panel (InboxMarks.WaitsForLimit). Unset (the tests), no.
    /// </summary>
    internal Func<bool> KnowsClaudeActivity { get; init; } = () => false;

    /// <summary>
    /// Whether a session of the task has a turn in flight right now, by the session list (the App's ClaudeTaskActions:
    /// WorkingCount above 0, or Deskbar taking a message to it), the same test the panel's TasksBoard.Busy makes. Read only
    /// while KnowsClaudeActivity says there is a list (ClaudeBusyTest). Unset (the tests), never.
    /// </summary>
    internal Func<TaskItem, bool> ClaudeBusy { get; init; } = _ => false;

    // THE BAR ASKS THE SESSION LIST, AS THE PANEL DOES (Deskbar task f32b14d0, 2026-12-04; Petre, with a screenshot of the
    // bar reading "2 working" over the footer's "1/6": "2 working, but 1/6"). The bar's marks took no busy test, so
    // InboxTabs.MarkOf fell back to "a live session is at work": a session that had ended its turn twenty minutes before
    // still drew a spinner on its line and was counted under "working", while the footer's stepper counts only the turns in
    // flight (ClaudeRunning). The panel has asked the list since task 10b49554 (TasksBoard.Busy); now the bar does too,
    // through the same test. With no list (the feature off, nothing read yet) there is no test and the old rule stands, as
    // on the panel before its first list: nothing says the sessions are idle, and the footer's stepper is hidden then too.
    Func<TaskItem, bool>? ClaudeBusyTest => KnowsClaudeActivity() ? ClaudeBusy : null;

    // Repaints the task list when the session list moves (ClaudeTaskActions.Changed, every poll and every message taken):
    // a turn starting or ending changes a line's mark and the working button's count without changing the board, so the
    // board's own pulse (TaskService.Changed) would leave them stale. The paint compares its shape and draws nothing when
    // nothing it shows changed, so a poll costs a comparison. Left unset (the tests), only the board's pulse repaints.
    // Skipped while the list must wait (a press, a drag, a menu open, a title being edited: TaskListMustWait): there
    // PaintTaskList would ask for a whole rebuild of the bar once it is over, and a poll's news is not worth that. The next
    // poll, 15 seconds on (ClaudeSessions.Poll), or any board pulse catches the list up.
    internal IObservable<System.Reactive.Unit>? ClaudeActivityChanges
    {
        init
        {
            claudeActivityChanges?.Dispose();
            claudeActivityChanges = value?.Subscribe(_ => Dispatcher.InvokeAsync(() =>
            {
                if (!TaskListMustWait) PaintTaskList();
            }));
        }
    }

    IDisposable? claudeActivityChanges;

    // The line's state mark, from its task as the panel reads it (InboxTabs.MarkOf), working or idle by the session list
    // (ClaudeBusyTest). An open pull request of the task's own, by GitHub's last answer, makes an idle line "waits for
    // merge", as on the panel.
    InboxMark BarMarkOf(TaskLine line) =>
        taskService is { } service && service.Board.Tasks.FirstOrDefault(t => t.Id == line.Id) is { } task
            ? InboxTabs.MarkOf(task, InboxMarks.WaitsForLimit(KnowsClaudeActivity(), service.WakeWaitsForUsage, ClaudeBusyTest), busy: ClaudeBusyTest, hollow: _ => line.Delivery.Shipping, asksPermission: AsksPermission,
                @unchecked: _ => line.Delivery.Unchecked, waitsForMerge: t => InboxTabs.HasOpenPullRequest(t, service.StateOf),
                waitsForMachine: InboxMarks.WaitsForMachine(KnowsClaudeActivity()),
                // Queued for a slot (task 0a64f87a): the panel's own test, so the bar's line wears the panel's queue mark.
                waitsForSlot: InboxMarks.SlotWait(KnowsClaudeActivity(), service.WaitsForSlot, ClaudeBusyTest, service.WakeWaitsForUsage))
            : line.Claudes ? InboxMark.Idle : InboxMark.Note;

    // The caption's count on the Waiting on you block's first line, or null on every other line. The block is the bar's
    // own (the questions and the Done tasks, TaskBoard.Pinned); its size is taken before the fold, so the lines folded
    // into "+N more waiting on you" count too.
    int? CaptionCount(TaskLine line) =>
        CarriesCaption(line, shownTaskLines) ? unfoldedTaskLines.Count(l => l.GroupKey == "waiting") : null;

    // Whether the line heads the Waiting on you block among these lines, and so carries the caption there.
    static bool CarriesCaption(TaskLine line, IReadOnlyList<TaskLine> lines) =>
        line.GroupKey == "waiting" && lines.FirstOrDefault(l => l.GroupKey == "waiting")?.Id == line.Id;

    double InboxBarMarkSize => Math.Round(Text(9.5) * 1.5);

    // A line's content in the Inbox look (see the header). The Border is what the selection and the glow paint.
    Border InboxLineFrame(TaskLine line)
    {
        var mark = BarMarkOf(line);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(InboxBarMarkSize) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        if (CaptionCount(line) is { } count)
        {
            var caption = InboxBarCaption(count);
            Grid.SetColumnSpan(caption, 2);
            grid.Children.Add(caption);
        }

        // The mark at the first title row's height; Undo in its place while the line is closing.
        UIElement lead = line.Closing ? UndoButton(line) : InboxMarks.Icon(InboxMarks.IconOf(mark), InboxBarMarkSize, InboxMarks.InkOf(mark), BarSurface.Solid,
            turning: mark == InboxMark.Working);
        if (lead is FrameworkElement leadElement)
        {
            leadElement.VerticalAlignment = VerticalAlignment.Top;
            leadElement.HorizontalAlignment = HorizontalAlignment.Center;
            leadElement.Margin = new Thickness(0, Math.Max(0, (TaskTextLineHeight - InboxBarMarkSize) / 2), 0, 0);
            if (!line.Closing)
            {
                leadElement.Tag = InboxBarMarkTag;
                AutomationProperties.SetName(leadElement, InboxMarks.WordsOf(mark));
            }
        }
        Grid.SetRow(lead, 1);
        grid.Children.Add(lead);

        // ONE ROW (task 891caa7c, the owner picked option A of the denser-lines mockup): the title takes the room and wraps
        // to its second row when it must; the workspace sits at the right end of the title's FIRST row, top-aligned to it,
        // so a one-row title is one row of line. The chip used to be a row of its own under the title.
        var text = new Grid { Margin = new Thickness(7, 0, 0, 0) };
        text.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        text.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        text.Children.Add(editingTask == line.Id && !line.Closing ? TitleOrEditor(line) : InboxBarTitle(line));
        // The server chip (Deskbar task 5602b339) sits left of the workspace chip, both at the title's first row's right end.
        var chips = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        if (line.HostMachine is { } machine && line.Host.HasValue) chips.Children.Add(InboxBarHostChip(line, line.Host.Value, machine));
        if (line.WorkspaceName is not null) chips.Children.Add(InboxBarChip(line));
        if (chips.Children.Count > 0)
        {
            Grid.SetColumn(chips, 1);
            text.Children.Add(chips);
        }
        Grid.SetRow(text, 1);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        // A closed line in its undo window is dimmed, all but its Undo, as today's line is.
        if (line.Closing) text.Opacity = 0.45;

        var selected = selection.IsSelected(line.Id);
        return new Border
        {
            Tag = InboxBarLineTag,
            // No edge of its own: the selection's brush is set on it as on today's frame, and stays invisible. A server
            // line is the exception, with a 1 DIP cyan ring (task 01a5a5b8, LineEdgeOf); its padding gives that DIP back on
            // every side, so its text sits exactly where any other line's does.
            BorderThickness = new Thickness(WearsRing(line) ? 1 : 0),
            BorderBrush = LineEdgeOf(line, selected),
            Background = LineFillOf(selected),
            CornerRadius = new CornerRadius(9),
            // 2 DIP above and below the text (was 4 and 5 while the chip had its own row): the denser line of task 891caa7c.
            Padding = WearsRing(line) ? new Thickness(4, 1, 5, 1) : new Thickness(5, 2, 6, 2),
            Child = grid,
            // A permission question waiting on this line's session is said in the tooltip, above the bar's own text for
            // the line (TipOf, the Button's tooltip, which shows whenever this one is null).
            ToolTip = PermissionWords(line.Id) is { } asked && !line.Closing ? $"{asked}\n{TipOf(line)}" : null,
        };
    }

    // The title, two rows at most, in the bar's text size (TextOf's line height and cut).
    TextBlock InboxBarTitle(TaskLine line)
    {
        var lineHeight = TaskTextLineHeight;
        var title = new TextBlock
        {
            Tag = "task-text",
            FontSize = Text(9.5),
            Foreground = InboxLook.Ink,
            FontWeight = line.Important ? FontWeights.Bold : line.Claudes ? FontWeights.SemiBold : FontWeights.Normal,
            FontStyle = line.Urgent ? FontStyles.Italic : FontStyles.Normal,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            LineHeight = lineHeight,
            MaxHeight = 2 * lineHeight,
            // Struck through in the undo window and on a closed task (task 36e8f75c).
            TextDecorations = line.Closing || line.Status == TaskStatus.Closed ? TextDecorations.Strikethrough : null,
        };
        // A priority task (Deskbar task 861bbb5a): a small orange arrow first, as on the panel's line (TasksWindow.PriorityArrow).
        if (line.Priority) title.Inlines.Add(TasksWindow.PriorityArrow());
        // An evergreen task (Deskbar task 81c9650c): the green Sync glyph next, as on the panel's line (TasksWindow.EvergreenGlyph).
        if (line.Evergreen) title.Inlines.Add(TasksWindow.EvergreenGlyph(Text(8)));
        if (line.ParentTitle is not null)
            title.Inlines.Add(new Run(TaskViews.Breadcrumb(line.ParentTitle, full: false)) { Foreground = InboxLook.Ink2, FontWeight = FontWeights.Normal, FontStyle = FontStyles.Normal });
        // Who the other people are (Deskbar task 6808d744), as on the panel's line (TasksWindow.PeopleRun).
        if (line.PeopleLabel.Length > 0) title.Inlines.Add(TasksWindow.PeopleRun(line.PeopleLabel));
        title.Inlines.Add(new Run(FirstLine(line.Title)));
        if (line.SubtaskCount > 0)
            title.Inlines.Add(new Run(TaskViews.SubtaskCountSeparator + TaskViews.SubtaskCountText(line.SubtaskCount))
                { Foreground = InboxLook.Ink2, FontWeight = FontWeights.Normal, FontStyle = FontStyles.Normal });
        return title;
    }

    // The widest the workspace may grow at the right end of the title's row, in the bar's text size so a larger text
    // setting keeps the same share. About 64 DIP at the default size: "Personal" or "Deskbar" whole, a longer name ends in
    // "…" and is whole in the tooltip. The title keeps the rest of the row.
    double InboxBarChipMaxWidth => Math.Round(Text(8.5) * 7.5);

    // The chip's button: its content and nothing else, so no hover wash (see InboxBarChip). The face's transparent
    // background still takes the press.
    static readonly ControlTemplate InboxBarChipTemplate = Sealed((ControlTemplate)XamlReader.Parse(
        """
        <ControlTemplate TargetType="Button" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <ContentPresenter />
        </ControlTemplate>
        """));

    // The chip's name: the second ink at rest, the first ink while the pointer is on the chip's button, which is the
    // chip's only hover sign. Both inks read at 4.5 to 1 or better on the line's hover (FloatingBarTaskListTests).
    static readonly Style InboxBarChipNameStyle = SealedStyle(InboxLook.Ink2);

    // The server chip's name (Deskbar task f5789254, "bright"): cyan at rest, the first ink under the pointer, so the
    // bright chip keeps the hover sign the workspace chip has.
    static readonly Style InboxBarServerNameStyle = SealedStyle(InboxLook.ServerCyan);

    static Style SealedStyle(Brush rest)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.ForegroundProperty, rest));
        var hover = new DataTrigger
        {
            Binding = new System.Windows.Data.Binding(nameof(IsMouseOver))
                { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1) },
            Value = true,
        };
        hover.Setters.Add(new Setter(TextBlock.ForegroundProperty, InboxLook.Ink));
        style.Triggers.Add(hover);
        style.Seal();
        return style;
    }

    // The workspace at the right end of the title's first row: a dot in its colour and its full name, trimmed; no pill
    // edge or fill any more (task 891caa7c: the pill's edge read as one more box on a line that should be quiet). The
    // move menu on a click, as today's chip (OpenTaskMoveMenu). A line in its undo window has a plain chip: its task is
    // closed. It stands exactly one title row tall and centres its words in it, so it lines up with the title's first row
    // whether the title takes one row or two.
    UIElement InboxBarChip(TaskLine line)
    {
        var name = line.WorkspaceName ?? "";
        // A DockPanel, not a horizontal StackPanel: a StackPanel gives the name all the width it wants, so a long name was
        // cut off with no "…"; docked after the dot it gets what is left of the chip's cap (InboxBarChipMaxWidth), and trims.
        var content = new DockPanel { LastChildFill = true };
        var dot = new System.Windows.Shapes.Ellipse
        {
            Width = 6, Height = 6, Fill = line.Colour ?? InboxLook.Ink2, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(dot, Dock.Left);
        content.Children.Add(dot);
        // The name's ink comes from InboxBarChipNameStyle, not a local value, so the style's hover trigger can brighten it.
        content.Children.Add(new TextBlock
        {
            Text = name, FontSize = Text(8.5), Style = InboxBarChipNameStyle, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var face = new Border
        {
            Tag = "task-workspace",
            // Transparent, not null: the whole face, gaps included, takes the press that opens the move menu.
            Background = Brushes.Transparent,
            Height = TaskTextLineHeight,
            Padding = new Thickness(2, 0, 2, 0),
            Child = content,
            ToolTip = $"On {name}",
        };
        var margin = new Thickness(6, 0, 0, 0);
        if (line.Closing)
            return new Border { Child = face, VerticalAlignment = VerticalAlignment.Top, MaxWidth = InboxBarChipMaxWidth, Margin = margin };
        Button? button = null;
        button = TaskButton("Move to workspace", face, () => OpenTaskMoveMenu(line.Id, button), $"On {name}: move to another workspace",
            ignoredWhen: TaskClickIgnored);
        // No wash of its own on hover: with the pill's opaque fill gone, the shell template's 12% white wash would land on
        // top of the line's own hover wash, and the name would read at about 4.3 to 1 there. The name brightens instead.
        button.Template = InboxBarChipTemplate;
        button.VerticalAlignment = VerticalAlignment.Top;
        button.MaxWidth = InboxBarChipMaxWidth;
        button.Margin = margin;
        return button;
    }

    /// <summary>The automation name of a bar line's server chip (Deskbar task 5602b339), for the tests.</summary>
    internal const string HostChipName = "Tasks on this server";

    // THE SERVER CHIP (Deskbar task 5602b339; Petre picked option B of https://claude.ai/artifact/WaWndkBnxZM7Jq1dBwm4fx,
    // the machine's name in an outlined pill, and "when i click on it, filter the tasks running on it"): a task whose live
    // session runs on a paired server names that machine, and a press opens the panel listing only the tasks running there
    // (OpenServer, TasksBoard.ShowOnServer). A pill with no dot, so it never reads as a workspace chip.
    // BRIGHT (Deskbar task f5789254, "bright, everywhere"): cyan words and edge on a cyan tint (InboxLook.ServerCyan), as
    // the panel's lines and the page's header draw it (TasksWindow.HostChip); a line in its undo window keeps the grey
    // outline, its task is closed. The words' cyan comes from InboxBarServerNameStyle, not a local value, so its hover
    // trigger can still brighten them under the pointer (InboxBarChipTemplate has no hover of its own).
    UIElement InboxBarHostChip(TaskLine line, Guid host, string machine)
    {
        var name = new TextBlock
        {
            Text = machine, FontSize = Text(8), Style = line.Closing ? InboxBarChipNameStyle : InboxBarServerNameStyle,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var face = new Border
        {
            Tag = "task-host",
            Background = line.Closing ? Brushes.Transparent : InboxLook.ServerFill,
            Height = TaskTextLineHeight - 2,
            Padding = new Thickness(5, 0, 5, 0),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = line.Closing ? InboxLook.Ink3 : InboxLook.ServerCyan,
            Child = name,
            ToolTip = $"Runs on {machine}",
        };
        var margin = new Thickness(6, 1, 0, 0);
        if (line.Closing || OpenServer is null) return new Border { Child = face, VerticalAlignment = VerticalAlignment.Top, Margin = margin };
        var button = TaskButton(HostChipName, face, () => OpenServer?.Invoke(host), $"Runs on {machine}. Click to list only the tasks running there.",
            ignoredWhen: TaskClickIgnored);
        button.Template = InboxBarChipTemplate;
        button.VerticalAlignment = VerticalAlignment.Top;
        button.Margin = margin;
        return button;
    }

    // "NEEDS YOU" and the count, as the panel's section captions read. A press on it is the caption's own: it is inside
    // the first task's line, and must not open that task or start its drag.
    FrameworkElement InboxBarCaption(int count)
    {
        var caption = new StackPanel
        {
            Tag = InboxBarCaptionTag,
            Orientation = Orientation.Horizontal,
            Background = Brushes.Transparent,
            Margin = new Thickness(0, 0, 0, 4),
            ToolTip = count == 1 ? "1 task needs you" : $"{count} tasks need you",
        };
        caption.Children.Add(new TextBlock { Text = "NEEDS YOU", FontSize = Text(7.5), FontWeight = FontWeights.SemiBold, Foreground = InboxLook.Ink2 });
        caption.Children.Add(new TextBlock { Text = $"{count}", FontSize = Text(7.5), FontWeight = FontWeights.SemiBold, Foreground = InboxLook.Ink, Margin = new Thickness(6, 0, 0, 0) });
        AutomationProperties.SetName(caption, $"Needs you {count}");
        caption.MouseLeftButtonDown += (_, e) => e.Handled = true;
        caption.MouseLeftButtonUp += (_, e) => e.Handled = true;
        return caption;
    }

    // "+N more waiting on you" in the Inbox look: the words in the second ink, never amber; the question mark in amber in
    // the mark's place when a folded task asks something. The same Button, click and tooltip (WaitingGroupButton).
    Border InboxGroupFrame(WaitingFold fold)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(InboxBarMarkSize) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (fold.Questions > 0)
        {
            var ask = InboxMarks.Icon("ask", InboxBarMarkSize, InboxLook.Amber, BarSurface.Solid);
            ask.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(ask);
        }
        var words = new TextBlock
        {
            Tag = "task-waiting-group-text",
            Text = WaitingGroupText(fold),
            FontSize = Text(9.5),
            Foreground = InboxLook.Ink2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(words, 1);
        grid.Children.Add(words);
        return new Border
        {
            BorderThickness = new Thickness(0),
            BorderBrush = Brushes.Transparent,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(5, 3, 6, 3),
            Child = grid,
        };
    }

    /// <summary>For the tests: whether the bar draws its lines in the Inbox look.</summary>
    internal bool TaskLinesInInboxLook => InboxBarOn;
}
