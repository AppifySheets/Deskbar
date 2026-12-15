using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE "RUNNING · PENDING" CHIP AND ITS LIST (Deskbar task bb7c200c; Petre: "starting a new task shouldn't open a new window
// immediately. let it start in the bg and show me a separate chip for all tasks that are running AND are pending so i can
// interact with the newly added task", option A of https://claude.ai/artifact/XuWMsG3TAp9skD9MBwxr4s). What it counts and
// in which order is Deskbar.Core.Tasks.ClaudeRuns; this file draws it and its list.
//
// WHERE: the last pill in the kind row (FloatingBar.KindButtons.cs), after "working", in the working mark's blue so it does
// not read as one more "working". It counts every assignee's tasks, so it is drawn whether or not "Claude lines on the bar"
// is ticked: that box only puts Petre's own Claude tasks back as lines, and the ones assigned to Claude are off the bar
// either way.
//
// A PRESS drops a list at the pointer on the chip (a ContextMenu, so Esc and a click away close it, and the bar holds still while it is
// open, HoldFadeWhileOpen): "Pending" and its tasks, then "Running" and its tasks, each line the title and its state in the
// quiet ink. The task the last add-box start was for (ClaudeTaskActions.LastAddStart) is lit, bold on the hover colour, so the
// one Petre just started is easy to find. A click on a line opens that task's own window (OpenTaskWindow, the line menu's
// "Open in window"), which is where he talks to it.
public partial class FloatingBar
{
    /// <summary>
    /// Whether a start of the task is in flight, asked for and its session not found yet (the App's
    /// ClaudeTaskActions.Starting, ClaudeSessions.Starting). The change pulses ClaudeActivityChanges, which repaints the chip.
    /// Unset (the tests), never.
    /// </summary>
    internal Func<TaskItem, bool> ClaudeStarting { get; init; } = _ => false;

    /// <summary>
    /// The task the last add-box start was for (the App's ClaudeTaskActions.LastAddStart), lit in the chip's list. Unset (the
    /// tests), none.
    /// </summary>
    internal Func<Maybe<Guid>> LastAddStart { get; init; } = () => Maybe<Guid>.None;

    internal const string RunChipTag = "task-runs";

    // What the chip last drew, for the tests and for the press (the list is built from it, so it shows what the chip said).
    IReadOnlyList<RunEntry> shownRuns = [];

    /// <summary>For the tests: the tasks the chip counts, in the list's order (none while it is hidden).</summary>
    internal IReadOnlyList<RunEntry> RunsShown => shownRuns;

    /// <summary>For the tests: the chip's words ("1 working · 3 idle · 2 pending · 1 held"), or "" while it is hidden.</summary>
    internal string RunChipText => ClaudeRuns.TextOf(shownRuns);

    // The tasks the chip counts now, in the list's order (ClaudeRuns). Only a task that could count is asked for its mark:
    // an open, unsnoozed one with a live session, a start in flight, a "Waits to" or limit line, or a line the busy machine
    // holds it by (task e543e92e: a session paused for the load whose process has gone still carries on without him once
    // the load drops, so it is pending like the rest of the machine hold, ClaudeRuns' header).
    IReadOnlyList<RunEntry> RunEntriesNow()
    {
        if (taskService is not { } service) return [];
        var busy = ClaudeBusyTest;
        var knows = KnowsClaudeActivity();
        // With the wakes the usage holds (Deskbar task a70d8864), as the panel's Usage limit counts them.
        var limit = InboxMarks.WaitsForLimit(knows, service.WakeWaitsForUsage, busy);
        // The panel's own test for "Machine busy" (TasksBoard.Inbox's SplitOf), so the chip's pending half holds what the
        // Claude card's teal chip counts (task e543e92e).
        var machine = InboxMarks.WaitsForMachine(knows);
        // Read once per pass: ReplyTimes merges two maps on each read (Deskbar task 85207bf6).
        var replyTimes = service.ReplyTimes;
        bool Replied(TaskItem t) => RepliedTasks.LastWordIsYours(t, replyTimes, service.TurnsStarted, service.TurnsEnded);
        // The panel's own test for "Waiting for a slot" (InboxMarks.SlotWait, as TasksBoard.Inbox's SplitOf), so the list and
        // the panel agree; the mark gets it too (task 0a64f87a), as the panel's lines do.
        var slot = InboxMarks.SlotWait(knows, service.WaitsForSlot, busy, service.WakeWaitsForUsage);
        bool WaitsForSlot(TaskItem t) => slot?.Invoke(t) == true;
        InboxMark MarkOf(TaskItem t) =>
            InboxTabs.MarkOf(t, limit, busy: busy, hollow: x => service.DeliveryOf(x).Shipping, asksPermission: AsksPermission,
                @unchecked: x => service.DeliveryOf(x).Unchecked, replied: Replied, waitsForMachine: machine, waitsForSlot: slot);
        return ClaudeRuns.Order(service.Board.Tasks
            .Where(t => t is { IsOpen: true, IsSnoozed: false })
            .Select(t => (Task: t, Starting: ClaudeStarting(t), Slot: WaitsForSlot(t)))
            // A held task counts with or without a session (task 5e98db4d, ClaudeRuns' header), so its line lets it through.
            .Where(x => x.Task.HasLiveSession || x.Starting || x.Slot || limit(x.Task) || machine(x.Task) || ReserveStop.IsHeld(x.Task.StatusLine))
            .Select(x => ClaudeRuns.EntryOf(x.Task, MarkOf(x.Task), x.Starting, x.Slot, busy?.Invoke(x.Task) == true))
            .Where(entry => entry.HasValue).Select(entry => entry.Value));
    }

    // The chip's part of the paint's shape: a task coming or going, its phase, its words or its title repaints the row.
    static string RunsShape(IReadOnlyList<RunEntry> runs) =>
        string.Join(';', runs.Select(r => $"{r.Id}:{r.Phase}:{r.Words}:{r.Title}"));

    // The chip, or none when nothing runs or waits to (PaintKindButtons adds it after the kind buttons).
    Button? RunChip(IReadOnlyList<RunEntry> runs)
    {
        shownRuns = runs;
        if (runs.Count == 0) return null;
        var ink = InboxMarks.InkOf(InboxMark.Working);
        var icon = InboxMarks.Icon(InboxMarks.IconOf(InboxMark.Working), InboxBarMarkSize, ink, TaskButtonFill);
        icon.VerticalAlignment = VerticalAlignment.Center;
        var words = new TextBlock
        {
            Text = ClaudeRuns.TextOf(runs),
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
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, words } },
        };
        // The click guard the kind buttons take (TaskClickIgnored): the row moves when lines come and go above the notes.
        var chip = TaskButton(ClaudeRuns.TextOf(runs), face, OpenRunList,
            "Claude's tasks, running, about to run and held by you. Press for the list; a line opens its task.", TaskClickIgnored);
        chip.Tag = RunChipTag;
        chip.Margin = new Thickness(0, 0, 4, 3);
        return chip;
    }

    // The list at the pointer, which is on the chip (see the header). Built from what the chip shows, so it never lists
    // other tasks than the chip counted. Its target is the bar, not the chip (OwnMenus.AtPointer: a target a rebuild
    // deletes takes its popup's placement with it, and the window names the screen whose scaling the menu is drawn at).
    void OpenRunList()
    {
        var menu = RunList(shownRuns, LastAddStart());
        HoldFadeWhileOpen(menu);
        menu.IsOpen = true;
    }

    /// <summary>The chip's list for these tasks, the one in <paramref name="lit"/> lit (see the header).</summary>
    internal ContextMenu RunList(IReadOnlyList<RunEntry> runs, Maybe<Guid> lit)
    {
        var menu = OwnMenus.AtPointer(this);
        menu.Tag = RunChipTag;
        AutomationProperties.SetName(menu, "Claude's running, pending and held tasks");
        // Held by you last (task 5e98db4d): the tasks nothing runs until he lifts the hold.
        new[] { (Phase: RunPhase.Pending, Caption: "Pending"), (Phase: RunPhase.Running, Caption: "Running"), (Phase: RunPhase.Held, Caption: "Held by you") }
            .Select(part => (part.Caption, Entries: runs.Where(r => r.Phase == part.Phase).ToArray()))
            .Where(part => part.Entries.Length > 0).ToList()
            .ForEach(part =>
            {
                menu.Items.Add(new MenuItem { Header = part.Caption, IsEnabled = false, FontWeight = FontWeights.SemiBold });
                part.Entries.ToList().ForEach(entry => menu.Items.Add(RunListItem(entry, lit.HasValue && lit.Value == entry.Id)));
            });
        return menu;
    }

    // One task in the list: its first line, then its state in the quiet ink; a click opens its own window.
    MenuItem RunListItem(RunEntry entry, bool lit)
    {
        var title = new TextBlock
        {
            Text = FirstLine(entry.Title),
            MaxWidth = 340,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = lit ? FontWeights.Bold : FontWeights.Normal,
        };
        var words = new TextBlock { Text = entry.Words, Opacity = 0.6, Margin = new Thickness(8, 0, 0, 0) };
        var item = new MenuItem
        {
            Header = new StackPanel { Orientation = Orientation.Horizontal, Children = { title, words } },
            Tag = entry.Id,
            ToolTip = entry.Title,
        };
        // Lit: the menu's own highlight brush, so it reads as "this one" in whatever theme the menu is drawn in.
        if (lit) item.SetResourceReference(BackgroundProperty, SystemColors.HighlightBrushKey);
        if (lit) title.SetResourceReference(TextBlock.ForegroundProperty, SystemColors.HighlightTextBrushKey);
        AutomationProperties.SetName(item, $"{FirstLine(entry.Title)}, {entry.Words}");
        AutomationProperties.SetItemStatus(item, lit ? "lit" : entry.Phase.ToString());
        item.Click += (_, _) => OpenTaskWindow?.Invoke(entry.Id);
        return item;
    }
}
