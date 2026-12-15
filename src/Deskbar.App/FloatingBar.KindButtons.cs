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
// ONLY WHEN THE BAR IS FULL (Deskbar task 700c05fa, Deskbar-reports #25: with few tasks the buttons sent every look at a
// Claude task through the panel). Petre: "by default all tasks live in the main bar, only when the bar gets full Claude's
// tasks are grouped as they are now", and option B of https://claude.ai/artifact/9uqN4uhJhzMhXUNgQFTCBy, "kind by kind".
// So the Claude tasks are lines, with the Waiting on you block, its caption and its fold (FloatingBar.TaskList.cs), while
// they fit; once they do not, the kinds fold into their buttons one at a time, working first and questions last
// (BarKinds.FoldOrder), until the lines left fit. Which kinds fold is PaintTaskList's call (KindsToFoldNow); a kind not
// folded has no button, and its lines are on the list. With every kind folded the bar is the one described above.
//
// "Keep Claude lines when full" in the Inbox's Filter sheet (AppState.TasksPanel.ClaudeLinesOnBar, the box that used to read
// "Claude lines on the bar") folds nothing ever: the lines stay and the list scrolls.
public partial class FloatingBar
{
    // What a kind button's press does: App points it at TasksBoard.ShowKind. Left null (the bar's own tests), the buttons are
    // drawn and a press does nothing, so the tests can still read them.
    internal Action<BarKind>? OpenKind { get; init; }

    // A paired server's machine chip on a line (Deskbar task 5602b339): App points it at TasksBoard.ShowOnServer, the panel
    // listing only that server's tasks. Left null, the chip is drawn but does not click.
    internal Action<Guid>? OpenServer { get; init; }

    // A paired server's machine name by its id (App.MachineOf), for the chips; none while unknown. Left null, "the server".
    internal Func<Guid, Maybe<string>>? MachineOf { get; init; }

    // The Inbox's "Keep Claude lines when full" checkbox, as the panel saves it (see the header). No panel state yet is
    // unticked: kinds fold once the bar is full.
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
    /// The Claude lines a folded kind takes off the bar, in the pile's order, each with its kind: <c>Counted</c>, its kind's
    /// button counts it; <c>Mine</c>, it is one of Petre's lines (NeedsYou), so folding its kind takes it off the bar's list.
    /// A line counted but not his (another assignee's turn in flight) is only ever counted; one of his not counted (under
    /// "working" with no turn in flight, below) leaves the list with no button. A line of his not here at all stays a line
    /// whatever folds (PaintTaskList): one whose mark has no kind, and one the panel lists among the notes. Which kinds fold
    /// is the bar's call (FoldedKindLines, task 700c05fa): none while the lines fit.
    /// </summary>
    // IDLE WITH NO SESSION AT WORK STAYS A LINE (review of task a0dabf4c, finding 3). A Claude task assigned to Petre, in
    // progress or backlog, whose session is not live (he took it back in the panel, or a status change cleared its "went
    // quiet" mark) gets the Idle mark, but the panel draws it in its quadrant, on the Notes tab (InboxTabs.SectionOf: it is
    // not at work, TaskViews.AtWork). Counted as "working" it would send a press to the Claude tab, where it is not. So it
    // keeps a line among the notes, which is where the panel has it too. A replied question with no live session is idle
    // as well, but the panel puts it in the Claude tab's "Your reply", so it never keeps a line.
    //
    // "WORKING" IS THE TURNS IN FLIGHT, AS THE FOOTER'S STEPPER COUNTS THEM (Deskbar task f32b14d0, 2026-12-04, option A of
    // the question asked there; Petre's screenshot read "2 working" over "1/6"). Two rules made the button and the stepper
    // disagree. The button counted only tasks assigned to Petre (it counted the lines the bar used to draw), while the
    // stepper (ClaudeSessions.Slots, ClaudeRunning) counts every task's sessions. And the button counted every task the
    // panel's Claude tab holds: a session idle since its last turn, a replied question with no session, a start held by the
    // usage limit, none of which runs anything. So while there is a session list (ClaudeBusyTest):
    //   * a line counts under "working" only when a session of its task has a turn in flight (its mark is Working by the
    //     busy test), and that on a task of ANY assignee: most of Claude's running tasks are assigned to Claude, and they
    //     were the ones the stepper counted and the button missed;
    //   * a line of Petre's whose mark still falls under "working" without a turn in flight (Idle at work or replied,
    //     UsageLimit) leaves the bar with no button. The panel's Claude tab lists it, under Idle, Your reply or the usage
    //     limit; it waits on nothing from him, and as a line it would crowd the notes it never sat among.
    // The two can still differ by design, never by much: the stepper counts sessions and the button tasks (a task with two
    // sessions at work is one task), the stepper counts a session Deskbar woke in the last minute before the list shows it
    // working (ClaudeRunning's grace) and the manager never, and the list's working set holds a session through one quiet
    // poll (ClaudeActivity.HoldPolls). A mark that outranks Working in InboxTabs.MarkOf keeps a running turn out of this
    // button too: a permission held mid-step (under "questions" if the task is his, on no button if it is Claude's), a
    // went-quiet or usage-limit mark, and a task with no live session while Deskbar takes a message to it (not at work, so
    // Idle, and it keeps its line). A Done task of his with a turn in flight moves from "finished" to "working" until the
    // turn ends, as its panel line does (InboxTabs.DoneAtWork). With no list the old rules stand, the stepper is hidden
    // then, and only his lines count.
    IReadOnlyList<KindTaken> KindLinesOf(IEnumerable<TaskLine> claudeLines)
    {
        if (taskService is not { } service) return [];
        var byId = service.Board.Tasks.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
        var busy = ClaudeBusyTest;
        // Read once per pass: ReplyTimes merges two maps on each read (Deskbar task 85207bf6).
        var replyTimes = service.ReplyTimes;
        bool Replied(TaskItem t) => RepliedTasks.LastWordIsYours(t, replyTimes, service.TurnsStarted, service.TurnsEnded);
        KindFate FateOf(TaskLine line, TaskItem task) =>
            KindMarkOf(task, line, Replied, busy) is var mark && !NeedsYou(line)
                // Another assignee's line is never on the bar: it only counts, while its turn is in flight.
                ? busy is not null && mark == InboxMark.Working ? KindFate.CountedAs(BarKind.Working) : KindFate.LeftAlone
                // A held line (task 5e98db4d) is left alone on the same terms as the idle or not-started line it wore before
                // it had a mark: with no session at work it keeps its line, with one it leaves the list like an idle one.
                : mark is InboxMark.Idle or InboxMark.MergedNotRunning or InboxMark.HeldByYou && !Replied(task) && !TaskViews.AtWork(task) ? KindFate.LeftAlone
                : BarKinds.KindOf(mark) is { HasValue: true } kind
                    // Under "working" with no turn in flight: off the list, in no button (see above).
                    ? busy is not null && kind.Value == BarKind.Working && mark != InboxMark.Working ? KindFate.Off : KindFate.CountedAs(kind.Value)
                    : KindFate.LeftAlone;
        return claudeLines
            .Select(line => (Line: line, Fate: byId.TryGetValue(line.Id, out var task) ? FateOf(line, task) : KindFate.LeftAlone))
            .Where(x => x.Fate.Taken)
            .Select(x => new KindTaken(x.Line, x.Fate.Kind.GetValueOrDefault(BarKind.Working), x.Fate.Kind.HasValue, NeedsYou(x.Line)))
            .ToArray();
    }

    // What KindLinesOf does with one Claude line: LeftAlone (it stays a line if it is Petre's), Off (it leaves the list
    // with "working" and no button counts it) or CountedAs a kind (it leaves the list with that kind, whose button counts it).
    readonly record struct KindFate(bool Taken, Maybe<BarKind> Kind)
    {
        public static readonly KindFate LeftAlone = new(false, Maybe<BarKind>.None);
        public static readonly KindFate Off = new(true, Maybe<BarKind>.None);
        public static KindFate CountedAs(BarKind kind) => new(true, kind);
    }

    /// <summary>One Claude line a kind takes when it folds (see <see cref="KindLinesOf"/>). An Off line's kind is Working.</summary>
    internal readonly record struct KindTaken(TaskLine Line, BarKind Kind, bool Counted, bool Mine);

    /// <summary>
    /// What folding <paramref name="folded"/> does: <c>Counted</c>, each line those kinds' buttons count, with its kind;
    /// <c>OffTheList</c>, the ids of Petre's lines that leave the bar's list with them. No kind folded, nothing either.
    /// The selected task (<paramref name="keep"/>) keeps its line and is not counted (review of task 700c05fa): a terminal
    /// brought to the front selects its task (#477), and a line folded into a button could not show that.
    /// </summary>
    static (IReadOnlyList<(TaskLine Line, BarKind Kind)> Counted, IReadOnlySet<Guid> OffTheList) FoldedKindLines(
        IReadOnlyList<KindTaken> taken, IReadOnlySet<BarKind> folded, Maybe<Guid> keep = default)
    {
        var goes = taken.Where(t => folded.Contains(t.Kind) && !(t.Mine && keep.HasValue && t.Line.Id == keep.Value)).ToArray();
        return (goes.Where(t => t.Counted).Select(t => (t.Line, t.Kind)).ToArray(),
            goes.Where(t => t.Mine).Select(t => t.Line.Id).ToHashSet());
    }

    // No kind folds: the lines fit, or "Keep Claude lines when full" is ticked.
    static readonly IReadOnlySet<BarKind> NoKindsFolded = System.Collections.Immutable.ImmutableHashSet<BarKind>.Empty;

    // A Claude line's mark for its kind: the bar's own mark (BarMarkOf) plus the panel's one extra fact, whether Petre's
    // reply is the last word on the question (task 1500626c, RepliedTasks). The panel moves such a question to the Claude
    // tab's "Your reply" section with a working or idle mark, so here it never counts as a question, and a press on
    // "questions" never opens a section that holds fewer than the button said. Kept out of BarMarkOf, which also draws the
    // old lines. `busy` is the session list's test (ClaudeBusyTest), none without a list.
    InboxMark KindMarkOf(TaskItem task, TaskLine line, Func<TaskItem, bool> replied, Func<TaskItem, bool>? busy) =>
        InboxTabs.MarkOf(task, InboxMarks.WaitsForLimit(KnowsClaudeActivity(), taskService is { } usage ? usage.WakeWaitsForUsage : null, busy), busy: busy, hollow: _ => line.Delivery.Shipping,
            asksPermission: AsksPermission, @unchecked: _ => line.Delivery.Unchecked, replied: replied,
            waitsForMachine: InboxMarks.WaitsForMachine(KnowsClaudeActivity()),
            waitsForSlot: taskService is { } service ? InboxMarks.SlotWait(KnowsClaudeActivity(), service.WaitsForSlot, busy, service.WakeWaitsForUsage) : null);

    // What the buttons show, for the paint's shape: each kind, its count and the titles its tooltip names.
    static string KindsShape(IReadOnlyList<(TaskLine Line, BarKind Kind)> kinds) =>
        string.Join(';', kinds.Select(k => $"{k.Kind}:{k.Line.Id}:{k.Line.Title}"));

    // Draws the row afresh (PaintTaskList calls it only when its shape changed): the kind buttons, then the "running ·
    // pending" chip (task bb7c200c, FloatingBar.RunChip.cs) when Claude runs or is about to run anything.
    void PaintKindButtons(IReadOnlyList<(TaskLine Line, BarKind Kind)> kinds, IReadOnlyList<RunEntry> runs)
    {
        shownKinds = BarKinds.Count(kinds.Select(k => k.Kind));
        var runChip = RunChip(runs);
        if (taskKindsPanel is null) return;
        taskKindsPanel.Children.Clear();
        shownKinds.Select(kind => KindButton(kind, kinds.Where(k => k.Kind == kind.Kind).Select(k => k.Line).ToArray()))
            .ToList().ForEach(button => taskKindsPanel.Children.Add(button));
        if (runChip is not null) taskKindsPanel.Children.Add(runChip);
        taskKindsPanel.Visibility = taskKindsPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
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
        // THE RED MAINS' FIXES (Deskbar task ac76f81c, RedMainFixes): a merge whose task owns a red main's fix is counted
        // under "to merge" like any other, but the button says how many of them there are ("3 to merge, 1 fixes red main")
        // and its tooltip names them first, since every other task on that repository waits for them. The panel lists
        // them in a section of their own above To merge, where the button's press lands (BarKinds.SectionsOf).
        var owners = kind.Kind == BarKind.ToMerge && taskService is { } service
            ? service.Watch.RedMains.Values.Where(red => red.Owner.HasValue).Select(red => red.Owner.Value).ToHashSet()
            : new HashSet<Guid>();
        var redWords = BarKinds.RedMainWords(lines.Count(l => owners.Contains(l.Id)));
        lines = lines.OrderBy(l => owners.Contains(l.Id) ? 0 : 1).ToArray();
        var words = new TextBlock
        {
            Text = BarKinds.WordsOf(kind.Kind, kind.Count) + redWords,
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
        var tip = string.Join("\n", titles.Prepend($"{BarKinds.TextOf(kind)}{redWords}, in the tasks panel:"));
        var button = TaskButton(BarKinds.TextOf(kind) + redWords, face, () => OpenKind?.Invoke(kind.Kind), tip, TaskClickIgnored);
        button.Tag = KindButtonTag;
        button.Margin = new Thickness(0, 0, 4, 3);
        AutomationProperties.SetItemStatus(button, kind.Kind.ToString());
        return button;
    }
}
