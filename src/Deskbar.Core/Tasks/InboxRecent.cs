using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE INBOX'S RECENT TAB, pure (Deskbar task 21476d41). Petre, on task 3bec9b6d: "let's have a recent tab where i see things
// i added recently, i often want to open the task i just added and i want to see them easily". A task he has just added
// lands in whichever tab its state gives it (a note in Notes, one he started Claude on in Claude), under its workspace's
// caption, in its quadrant's order, so finding it again meant knowing where it went. Recent puts it at the top of one
// list instead.
//
// WHAT IT HOLDS: the lines the Inbox already has (InboxView.Lines, so every filter, the workspace scope and the Subtasks
// fold apply as on every other tab, and a task the Inbox does not list is not here either), picked by his last touch
// (see HOW IT IS DRAWN NOW). AddedByYou still decides whether adding a task counts as his touch: a task a Claude session
// filed from its own work (`task later`, `task add --session`, `task subtask`, TaskItem.FiledBySession) is not, since a
// single run can file twenty and they would push his own notes off the top. A task the manager session added, or one a
// session made with `task new` for the request he typed into its terminal, counts as his.
//
// HOW IT WAS DRAWN, until task 2a38121c: newest first by TaskItem.Created, under Added today, Yesterday, Earlier. Then,
// until task acca670c, as RECENTLY ACTIVE in tiers: Starting, Working now and Waiting for a slot on top (any task, whoever
// filed it), then Questions, then the rest by the day of their latest activity (when added, when the line's state began,
// his last comment). Tasks 2a38121c and 03b603f9 have the reasons.
//
// HOW IT IS DRAWN NOW (Deskbar task acca670c). Petre: "in the recent tab, give me an order of items i interacted with, so
// the last one i interacted at the top, etc." Asked whether running lines and questions should still lead, he picked "One
// list by my last touch": nothing is pinned above, and what a session does to a task (it runs, asks, finishes) does not
// move it. The other tabs already sort by state; Recent is the one that follows his hand.
// A task's LAST TOUCH (TouchedAt) is the latest of:
//   * when he added it, for a task he added (AddedByYou): adding is a touch, so a new task is first at once;
//   * his own last comment on it, an answer to a question included (an answer is his comment);
//   * when he last opened its page (TaskItem.Opened, stamped by TaskBoard.Opened from the app's clicks).
// Anything he does to a task he does on its page or by writing to it, so these three cover it.
// A DUPLICATE'S TOUCH COUNTS FOR THE TASK IT WAS FOLDED INTO (Deskbar task 5fcddb3a, Petre: "sort it out tasks don't show
// in recent"). On 2026-12-29 he added "c drive is full, free it up" with "Sort it out", and 34 seconds later the sort-out
// session closed it as a duplicate of a task from two days before. A closed task has no line, and the original's own last
// touch was old, so what he had just asked for was nowhere near the top of Recent. Now the original takes the duplicate's
// place, dated by his touch of it. The closed duplicate itself still has no line: the work goes on in the original.
// WHICH LINES: the lines whose task he touched in the last Days local days, whoever filed it: a task a session filed
// that he opened yesterday is his business now. A task he never touched is not here, however busy its session is.
// The copy's time is the touch, so the time the line shows is the time it is ordered by. The captions are the day of
// the touch, Today, Yesterday, Earlier: they split the one list by day and never reorder it.
// No workspace captions (each line wears its workspace's chip already, and runs by workspace would part the order), and no
// nesting: a subtask is its own line, its parent named in front of its title, because its parent may not be in the tab at
// all. The Pinned section is not repeated here (see InboxTab's comment).
//
// WHY 7 DAYS AND NOT "THE LAST N": the tab answers "what went on lately", and a fixed count would show a month-old note
// on a quiet week and cut off this morning's on a busy one. A week covers coming back on a Monday to what happened on
// the Friday before.
public static class InboxRecent
{
    /// <summary>How many local days the tab looks back, today included.</summary>
    public const int Days = 7;

    /// <summary>
    /// The view with its Recent lines (InboxView.Recent) worked out from its own lines (see the header): the lines whose
    /// task Petre touched in the last <see cref="Days"/> local days, his latest touch first, each line's time that touch.
    /// No Recent lines while the tabs do not apply (a search, Closed or Snoozed list the matches in one list).
    /// </summary>
    /// <param name="taskOf">The task a line is for; none drops the line.</param>
    /// <param name="duplicatesOf">The tasks closed as duplicates of a task, whose touches count as its own (see the header).</param>
    /// <param name="now">The clock's time.</param>
    /// <param name="zone">The zone whose calendar decides "today" and "yesterday" (the local one in the app).</param>
    public static InboxView With(InboxView view, Func<Guid, Maybe<TaskItem>> taskOf, Func<Guid, IEnumerable<TaskItem>> duplicatesOf,
        DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!view.Tabbed) return view with { Recent = [] };
        var today = DayOf(now, zone);
        return view with
        {
            // All's snoozed lines (Deskbar task 6dd66a82) stay out: a snoozed task is put away, not recent work. So does a
            // task waiting on others (71acc6ac): out of view until they answer, even when he touched it.
            Recent = view.Lines
                .Where(line => line.Section is not (InboxSection.Snoozed or InboxSection.WaitingOnOthers))
                .Select(line => (Line: line, Task: taskOf(line.Id)))
                .Where(x => x.Task.HasValue)
                // Nor a snoozed pinned task kept on top in the Pinned section (Deskbar task 074a1efc): its mark says snoozed.
                .Where(x => x.Line.Mark != InboxMark.Snoozed)
                .Select(x => (x.Line, Touched: LastTouch(duplicatesOf(x.Line.Id).Prepend(x.Task.Value))))
                .Where(x => x.Touched.HasValue)
                // Days before today; a touch stamped later than the clock (another machine's clock, a hand edit) is today's.
                .Select(x => (x.Line, Touched: x.Touched.Value, Ago: Math.Max(0, today.DayNumber - DayOf(x.Touched.Value, zone).DayNumber)))
                .Where(x => x.Ago < Days)
                // His latest touch first. Stable, so two lines touched in the same instant keep the order the other tabs
                // give them.
                .OrderByDescending(x => x.Touched)
                .Select(x => x.Line with { Tab = InboxTab.Recent, Section = SectionOf(x.Ago), Since = x.Touched, Nested = false, Group = null })
                .ToArray(),
        };
    }

    /// <summary>
    /// Petre's last touch of the task (see the header), or none when he never touched it: the latest of when he added it
    /// (only a task he added, <see cref="AddedByYou"/>), his own last comment on it and when he last opened its page
    /// (TaskItem.Opened).
    /// </summary>
    public static Maybe<DateTimeOffset> TouchedAt(TaskItem task) =>
        task.Comments
            .Where(IsHis)
            .Select(c => c.At)
            .Concat(AddedByYou(task) ? [task.Created] : [])
            .Concat(task.Opened.HasValue ? [task.Opened.Value] : [])
            .ToArray() is { Length: > 0 } touches
            ? touches.Max()
            : Maybe<DateTimeOffset>.None;

    // The latest of his touches of these tasks (a task and its duplicates), or none when he touched none of them.
    static Maybe<DateTimeOffset> LastTouch(IEnumerable<TaskItem> family) =>
        family.Select(TouchedAt).Where(at => at.HasValue).Select(at => at.Value).ToArray() is { Length: > 0 } touches
            ? touches.Max()
            : Maybe<DateTimeOffset>.None;

    // His own comment: no session wrote it and no session's `task comment` by id (FromClaude), the same test
    // TaskItem.IsHisToDeliver makes for the comments handed to Claude.
    static bool IsHis(TaskComment comment) => comment.SessionId.HasNoValue && !comment.FromClaude;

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

    // The line's caption in the tab: the day of his touch. Captions only split the one list by day (see the header).
    static InboxSection SectionOf(int daysAgo) => daysAgo switch
    {
        0 => InboxSection.AddedToday,
        1 => InboxSection.AddedYesterday,
        _ => InboxSection.AddedEarlier,
    };

    // The calendar day a time falls on in the zone.
    static DateOnly DayOf(DateTimeOffset at, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);
}
