using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE INBOX'S RECENT TAB, pure (Deskbar task 21476d41). Petre, on task 3bec9b6d: "let's have a recent tab where i see things
// i added recently, i often want to open the task i just added and i want to see them easily". A task he has just added
// lands in whichever tab its state gives it (a note in Notes, one he started Claude on in Claude), under its workspace's
// caption, in its quadrant's order, so finding it again meant knowing where it went. Recent puts it at the top of one
// list instead.
//
// WHAT IT HOLDS: the lines the Inbox already has (InboxView.Lines, so every filter, the workspace scope and the Subtasks
// fold apply as on every other tab, and a task the Inbox does not list is not here either) whose task:
//   * HE added (AddedByYou): not one a Claude session filed from its own work (`task later`, `task add --session`,
//     `task subtask`, TaskItem.FiledBySession). Those are many, a single run can file twenty, and they would push his own
//     notes off the top. A task the manager session added, or one a session made with `task new` for the request he typed
//     into its terminal, counts as his;
//   * was added in the last Days days, by the local calendar: today and the six days before it.
//
// HOW IT IS DRAWN, until task 2a38121c: newest first by TaskItem.Created, under Added today, Yesterday, Earlier. Petre,
// with a screenshot of the tab: "recent sort order seems wrong; tasks that have a question should go to the top and change
// their time mark to now", then "tasks that are in progress should be at the top, or what i added a comment to", "if it
// asked me a question 10 minutes ago and there's something else that's currently running, currently running goes to the
// top, doesn't matter if it was added a month ago" and "if it's currently active, it's recent". The order sorted by a time
// no line showed (when the task was added) while each line's time is how long it has been in its state, so a question
// asked a minute ago sat under lines marked 15m. Recent now means RECENTLY ACTIVE, drawn in three tiers:
//   * Working now: every line whose session is at work (InboxMark.Working), however old the task and whoever filed it,
//     newest state change first. Running is the most current thing there is, and the session cap keeps it short;
//   * Questions: the lines waiting on Petre's answer (Asks, AsksPermission, ReadyToMerge), newest question first;
//   * then the rest by the local day of their latest activity: Today, Yesterday, Earlier.
// PENDING JOINS RUNNING ON TOP (Deskbar task 03b603f9, Petre: "put working and pending at the top, not bottom in the
// inbox, so when i add a task, it's at the top of the list immediately, and in recents too"). A task he has just added
// with Claude started has no session yet, so it wore no working mark and sat under Today, below every running line and
// every question. Now the tab opens with the same three sections the other tabs put on top (InboxSection's comment):
// Starting (a start in flight, the same test Split is handed), Working now, then Waiting for a slot (a start or resume the
// session cap holds, which runs as soon as one frees), then Questions, then the days. Like a running line, a pending one is
// in the tab however old the task and whoever filed it.
// A line's ACTIVITY is the latest of when the task was added, when its state began (the line's own time, InboxLine.Since:
// when it asked, finished, last updated) and Petre's own last comment on it. The copy's time is set to that activity, so
// the time the line shows is the time it is ordered by, and a comment he just wrote reads "now". The two top tiers keep
// their own state time, which is already their activity unless he commented on them since.
// No workspace captions (each line wears its workspace's chip already, and runs by workspace would part the order), and no
// nesting: a subtask is its own line, its parent named in front of its title, because its parent may not be in the tab at
// all. The Pinned section is not repeated here (see InboxTab's comment).
//
// WHICH LINES: a running line always. Any other line only for a task he added (AddedByYou), and only while its activity
// falls in the last Days local days. A task he added a month ago that asked him something yesterday is back in Recent; one
// that has done nothing for a week is not.
//
// WHY 7 DAYS AND NOT "THE LAST N": the tab answers "what went on lately", and a fixed count would show a month-old note
// on a quiet week and cut off this morning's on a busy one. A week covers coming back on a Monday to what happened on
// the Friday before.
public static class InboxRecent
{
    /// <summary>How many local days the tab looks back, today included.</summary>
    public const int Days = 7;

    /// <summary>
    /// The view with its Recent lines (InboxView.Recent) worked out from its own lines (see the header): running lines,
    /// then questions, then the rest of Petre's tasks active in the last <see cref="Days"/> local days, each tier newest
    /// first, each line's time its latest activity. No Recent lines while the tabs do not apply (a search, Closed or
    /// Snoozed list the matches in one list).
    /// </summary>
    /// <param name="taskOf">The task a line is for; none drops the line.</param>
    /// <param name="now">The clock's time.</param>
    /// <param name="zone">The zone whose calendar decides "today" and "yesterday" (the local one in the app).</param>
    /// <param name="starting">Whether a start of the task is in flight (task 03b603f9, the same test InboxTabs.Split is
    /// handed). None: never.</param>
    /// <param name="freshStart">Whether the task's start went and its first turn is not seen yet (Deskbar task 517b54c2,
    /// the same test InboxTabs.Split is handed): starting too while its line is idle or not started. None: never.</param>
    public static InboxView With(InboxView view, Func<Guid, Maybe<TaskItem>> taskOf, DateTimeOffset now, TimeZoneInfo zone,
        Func<TaskItem, bool>? starting = null, Func<TaskItem, bool>? freshStart = null)
    {
        if (!view.Tabbed) return view with { Recent = [] };
        var today = DayOf(now, zone);
        return view with
        {
            // All's snoozed lines (Deskbar task 6dd66a82) stay out: a snoozed task is put away, not recent work.
            Recent = view.Lines
                .Where(line => line.Section is not (InboxSection.Snoozed or InboxSection.WaitingOnOthers))
                .Select(line => (Line: line, Task: taskOf(line.Id)))
                .Where(x => x.Task.HasValue)
                // Nor a snoozed pinned task kept on top in the Pinned section (Deskbar task 074a1efc): its mark says snoozed.
                .Where(x => x.Line.Mark != InboxMark.Snoozed)
                .Select(x => (x.Line, Task: x.Task.Value, Active: ActivityOf(x.Line, x.Task.Value)))
                // Days before today; an activity stamped later than the clock (another machine's clock, a hand edit) is today's.
                .Select(x => (x.Line, x.Task, x.Active, Ago: Math.Max(0, today.DayNumber - DayOf(x.Active, zone).DayNumber),
                    // A fresh start before its first turn (Deskbar task 517b54c2) counts as starting only while its line
                    // is quiet (idle or not started), as InboxTabs.ForStarting has it: never over a question or a hold.
                    Starting: starting?.Invoke(x.Task) == true
                        || x.Line.Mark is InboxMark.Idle or InboxMark.NotStarted && freshStart?.Invoke(x.Task) == true))
                .Where(x => OnTop(x.Line, x.Starting) || AddedByYou(x.Task) && x.Ago < Days)
                .Select(x => (x.Line, x.Active, Section: SectionOf(x.Line, x.Starting, x.Ago)))
                // Tier by section (spelled out, so the days' place in the enum does not matter), then the
                // newest activity first. Stable, so two lines active in the same instant keep the order the other tabs give them.
                .OrderBy(x => TierOf(x.Section))
                .ThenByDescending(x => x.Active)
                .Select(x => x.Line with { Tab = InboxTab.Recent, Section = x.Section, Since = x.Active, Nested = false, Group = null })
                .ToArray(),
        };
    }

    /// <summary>
    /// A line's latest activity (see the header): the latest of when its task was added, when the state its line shows
    /// began (InboxLine.Since) and Petre's own last comment on the task.
    /// </summary>
    public static DateTimeOffset ActivityOf(InboxLine line, TaskItem task) =>
        task.Comments
            .Where(IsHis)
            .Select(c => c.At)
            .Append(task.Created)
            .Append(line.Since)
            .Max();

    // His own comment: no session wrote it and no session's `task comment` by id (FromClaude), the same test
    // TaskItem.IsHisToDeliver makes for the comments handed to Claude.
    static bool IsHis(TaskComment comment) => comment.SessionId.HasNoValue && !comment.FromClaude;

    // The marks of a line waiting on his answer: a question, a permission prompt, a merge asked for.
    static bool Asks(InboxMark mark) => mark is InboxMark.Asks or InboxMark.AsksPermission or InboxMark.ReadyToMerge;

    /// <summary>
    /// Whether the task counts as one Petre added (see the header): every task but one a Claude session filed from its own
    /// work (TaskItem.FiledBySession).
    /// </summary>
    public static bool AddedByYou(TaskItem task) => !task.FiledBySession;

    /// <summary>
    /// The task Petre filed last (Deskbar task 4755ed42, "add a button, near the bottom, that will open the last filed
    /// task"): the newest by <see cref="TaskItem.Created"/> among the open tasks he added (<see cref="AddedByYou"/>). Closed
    /// tasks are passed over: the panel cannot open one from the bar (TasksBoard.ShowTask's refresh drops a closed task from
    /// the selection, TaskSelection.KeepOnly, so its page never opens), and a task he has just closed is not the one he is
    /// looking for. A helper task (the one Deskbar makes for a session another session started, TaskItem.IsHelper) is no
    /// task he filed, so it is passed over too. None while the board holds no such task. The bar's footer button
    /// (FloatingBar.InboxFooter.cs) opens what this returns; it is painted on every scroll, hence one pass, not a sort.
    /// </summary>
    public static Maybe<TaskItem> LastFiled(IEnumerable<TaskItem> tasks) =>
        tasks
            .Where(task => task.IsOpen && AddedByYou(task) && !task.IsHelper)
            .MaxBy(task => task.Created) is { } newest ? Maybe.From(newest) : Maybe<TaskItem>.None;

    // The lines that are in the tab whatever their age and whoever filed them (task 03b603f9): starting, working, or
    // waiting for a slot. Starting is asked of the task itself, never read from the line's drawn section: a subtask drawn
    // under its parent wears the parent's section, and a pinned one wears Pinned, while Recent flattens both (review of
    // task 03b603f9). The other two come from the line's own mark, as the run chip reads them.
    static bool OnTop(InboxLine line, bool starting) =>
        starting || line.Mark is InboxMark.Working or InboxMark.WaitsForSlot;

    // The line's caption in the tab: Starting, Working now, Waiting for a slot, Questions, else the day of its latest
    // activity.
    static InboxSection SectionOf(InboxLine line, bool starting, int daysAgo) =>
        starting ? InboxSection.Starting
        : line.Mark == InboxMark.Working ? InboxSection.WorkingNow
        : line.Mark == InboxMark.WaitsForSlot ? InboxSection.WaitingForSlot
        : Asks(line.Mark) ? InboxSection.Questions
        : daysAgo switch
        {
            0 => InboxSection.AddedToday,
            1 => InboxSection.AddedYesterday,
            _ => InboxSection.AddedEarlier,
        };

    // The caption's place in the tab: starting, running and waiting for a slot first, questions next, then the days in
    // their own order.
    static int TierOf(InboxSection section) => section switch
    {
        InboxSection.Starting => 0,
        InboxSection.WorkingNow => 1,
        InboxSection.WaitingForSlot => 2,
        InboxSection.Questions => 3,
        _ => 4,
    };

    // The calendar day a time falls on in the zone.
    static DateOnly DayOf(DateTimeOffset at, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);
}
