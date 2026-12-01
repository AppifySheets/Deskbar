using System.Windows;
using CSharpFunctionalExtensions;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE KIND BUTTONS ABOVE THE NOTES (Deskbar task a0dabf4c; Petre: "only show notes in my main bar, give tasks a button with
// a number and summary", then option C of the mockup, https://claude.ai/artifact/8XGmU4pJbUePhRCjJCK5c8: "one small button
// per kind"). The rules (which mark is which kind, the order, the words) are Deskbar.Core.Tasks.BarKinds; this file only
// draws them and hands the press to the App.
//
// WHAT CHANGES ON THE BAR. The list draws only notes (tasks with no Claude session). Every Claude task the list used to draw
// (the ones assigned to Petre, NeedsYou) is counted under its kind instead, and each kind with at least one task is one
// small pill in a row between the manager's question line and the notes: the kind's mark (the Inbox's own icon, so it reads
// the same as the panel's lines), the count in the mark's ink, then the words ("9 questions", "15 to merge", "9 to deploy",
// "58 finished", "30 working"). The row wraps on a narrow bar rather than clip. It sits outside the scrolling viewer, as the
// manager's line does, so a floating bar's three-line view shows it whatever the notes do.
//
// A PRESS opens the tasks panel on the kind's Inbox tab, scrolled to its section (OpenKind, set by the App to
// TasksBoard.ShowKind). It never closes the panel: "+N more" / "All tasks" is the toggle. The tooltip names the tasks behind
// the button, up to KindTipTitles of them, so a glance says what is there without opening anything.
//
// THE OLD WAY IS ONE CLICK BACK. The Inbox's Filter sheet has "Claude lines on the bar" (AppState.TasksPanel.ClaudeLinesOnBar);
// ticked, no button is drawn and the Claude tasks are lines again, with the Waiting on you block, its caption and its fold
// (FloatingBar.TaskList.cs), exactly as before.
public partial class FloatingBar
{
    // What a kind button's press does: App points it at TasksBoard.ShowKind. Left null (the bar's own tests), the buttons are
    // drawn and a press does nothing, so the tests can still read them.
    internal Action<BarKind>? OpenKind { get; init; }

    // The Inbox's "Claude lines on the bar" checkbox, as the panel saves it (see the header). No panel state yet is unticked:
    // the new bar.
    bool ClaudeLinesOnBar => manager.State.TasksPanel?.ClaudeLinesOnBar ?? false;

    // How many titles a button's tooltip lists before it says how many more there are.
    const int KindTipTitles = 15;

    internal const string KindButtonsTag = "task-kinds";
    internal const string KindButtonTag = "task-kind";

    // The row the buttons sit in, built once in BuildTaskList; and the kinds it last drew, for the tests.
    WrapPanel? taskKindsPanel;
    IReadOnlyList<BarKindCount> shownKinds = [];

    /// <summary>For the tests: the kind buttons on show, in order, with their counts (none while the row is hidden).</summary>
    internal IReadOnlyList<BarKindCount> TaskKindsShown => shownKinds;

    /// <summary>For the tests: what each kind button says, in order ("9 questions").</summary>
    internal IReadOnlyList<string> TaskKindTexts => shownKinds.Select(BarKinds.TextOf).ToArray();

    // The row, empty and hidden until a paint fills it. A height change (a button more, a wrap onto a second row) changes
    // the room a docked bar's lines have, so they are counted again, as for the add box.
    WrapPanel BuildKindButtons()
    {
        var row = new WrapPanel { Tag = KindButtonsTag, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 3) };
        row.SizeChanged += (_, e) =>
        {
            if (e.HeightChanged) QueueTaskListFit();
        };
        return row;
    }

    /// <summary>
    /// The Claude lines a kind button counts, each with its kind, in the pile's order. A Claude line left out stays a line
    /// on the bar (PaintTaskList): one whose mark has no kind, and one the panel lists among the notes (below).
    /// </summary>
    // IDLE WITH NO SESSION AT WORK STAYS A LINE (review of task a0dabf4c, finding 3). A Claude task assigned to Petre, in
    // progress or backlog, whose session is not live (he took it back in the panel, or a status change cleared its "went
    // quiet" mark) gets the Idle mark, but the panel draws it in its quadrant, on the Notes tab (InboxTabs.SectionOf: it is
    // not at work, TaskViews.AtWork). Counted as "working" it would send a press to the Claude tab, where it is not. So it
    // keeps a line among the notes, which is where the panel has it too. A replied question with no live session is idle
    // as well, but the panel puts it in the Claude tab's "Your reply", so that one is counted.
    IReadOnlyList<(TaskLine Line, BarKind Kind)> KindLinesOf(IEnumerable<TaskLine> claudeLines)
    {
        if (taskService is not { } service) return [];
        var byId = service.Board.Tasks.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
        bool Replied(TaskItem t) => RepliedTasks.LastWordIsYours(t, service.PromptTimes, service.TurnsStarted, service.TurnsEnded);
        Maybe<BarKind> KindOf(TaskLine line, TaskItem task) =>
            KindMarkOf(task, line, Replied) is var mark && mark == InboxMark.Idle && !Replied(task) ? Maybe<BarKind>.None : BarKinds.KindOf(mark);
        return claudeLines.Select(line => (Line: line, Kind: byId.TryGetValue(line.Id, out var task) ? KindOf(line, task) : Maybe<BarKind>.None))
            .Where(x => x.Kind.HasValue).Select(x => (x.Line, x.Kind.Value)).ToArray();
    }

    // A Claude line's mark for its kind: the bar's own mark (BarMarkOf) plus the panel's one extra fact, whether Petre's
    // reply is the last word on the question (task 1500626c, RepliedTasks). The panel moves such a question to the Claude
    // tab's "Your reply" section with a working or idle mark, so here it counts as working too, and a press on "questions"
    // never opens a section that holds fewer than the button said. Kept out of BarMarkOf, which also draws the old lines.
    InboxMark KindMarkOf(TaskItem task, TaskLine line, Func<TaskItem, bool> replied) =>
        InboxTabs.MarkOf(task, InboxMarks.WaitsForLimit(KnowsClaudeActivity()), hollow: _ => line.Delivery.Shipping, asksPermission: AsksPermission,
            @unchecked: _ => line.Delivery.Unchecked, replied: replied);

    // What the buttons show, for the paint's shape: each kind, its count and the titles its tooltip names.
    static string KindsShape(IReadOnlyList<(TaskLine Line, BarKind Kind)> kinds) =>
        string.Join(';', kinds.Select(k => $"{k.Kind}:{k.Line.Id}:{k.Line.Title}"));

    // Draws the row afresh (PaintTaskList calls it only when its shape changed).
    void PaintKindButtons(IReadOnlyList<(TaskLine Line, BarKind Kind)> kinds)
    {
        shownKinds = BarKinds.Count(kinds.Select(k => k.Kind));
        if (taskKindsPanel is null) return;
        taskKindsPanel.Children.Clear();
        shownKinds.Select(kind => KindButton(kind, kinds.Where(k => k.Kind == kind.Kind).Select(k => k.Line).ToArray()))
            .ToList().ForEach(button => taskKindsPanel.Children.Add(button));
        taskKindsPanel.Visibility = shownKinds.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // One pill: the mark, the count in the mark's ink, the words. Working's ink is the bar's dim grey rather than the
    // mark's blue: those tasks wait on nothing from Petre, so they should not pull the eye like the others.
    Button KindButton(BarKindCount kind, IReadOnlyList<TaskLine> lines)
    {
        var mark = BarKinds.MarkOf(kind.Kind);
        var ink = kind.Kind == BarKind.Working ? TaskDimInk : InboxMarks.InkOf(mark);
        var size = InboxBarMarkSize;
        var icon = InboxMarks.Icon(InboxMarks.IconOf(mark), size, ink, TaskButtonFill);
        icon.VerticalAlignment = VerticalAlignment.Center;
        var count = new TextBlock
        {
            Text = $"{kind.Count}",
            FontSize = Text(9.5),
            FontWeight = FontWeights.SemiBold,
            Foreground = ink,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
        };
        var words = new TextBlock
        {
            Text = BarKinds.WordsOf(kind.Kind, kind.Count),
            FontSize = Text(9.5),
            Foreground = TaskInk,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
        };
        var face = new Border
        {
            Background = TaskButtonFill,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(6, 1, 8, 1),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, count, words } },
        };
        var titles = lines.Take(KindTipTitles).Select(l => FirstLine(l.Title))
            .Concat(lines.Count > KindTipTitles ? new[] { $"and {lines.Count - KindTipTitles} more" } : Array.Empty<string>());
        var tip = string.Join("\n", titles.Prepend($"{BarKinds.TextOf(kind)}, in the tasks panel:"));
        var button = TaskButton(BarKinds.TextOf(kind), face, () => OpenKind?.Invoke(kind.Kind), tip, TaskClickIgnored);
        button.Tag = KindButtonTag;
        button.Margin = new Thickness(0, 0, 4, 3);
        AutomationProperties.SetItemStatus(button, kind.Kind.ToString());
        return button;
    }
}
