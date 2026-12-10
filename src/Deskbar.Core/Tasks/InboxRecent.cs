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
// HOW IT IS DRAWN: newest first, by TaskItem.Created, whatever the Sort menu says (the order IS the tab), under three
// captions by the local day it was added: Added today, Yesterday, Earlier. No workspace captions (each line wears its
// workspace's chip already, and runs by workspace would part the newest-first order), and no nesting: a subtask is its
// own line, its parent named in front of its title, because its parent may not be in the tab at all. The Pinned section
// is not repeated here (see InboxTab's comment).
//
// WHY 7 DAYS AND NOT "THE LAST N": the tab answers "what did I add lately", and a fixed count would show a month-old note
// on a quiet week and cut off this morning's on a busy one. A week covers coming back on a Monday to what was added on
// the Friday before.
public static class InboxRecent
{
    /// <summary>How many local days the tab looks back, today included.</summary>
    public const int Days = 7;

    /// <summary>
    /// The view with its Recent lines (InboxView.Recent) worked out from its own lines: the tasks added by Petre in the
    /// last <see cref="Days"/> local days, newest first, each under its day's section. No Recent lines while the tabs do
    /// not apply (a search, Closed or Snoozed list the matches in one list).
    /// </summary>
    /// <param name="taskOf">The task a line is for; none drops the line.</param>
    /// <param name="now">The clock's time.</param>
    /// <param name="zone">The zone whose calendar decides "today" and "yesterday" (the local one in the app).</param>
    public static InboxView With(InboxView view, Func<Guid, Maybe<TaskItem>> taskOf, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!view.Tabbed) return view with { Recent = [] };
        var today = DayOf(now, zone);
        return view with
        {
            Recent = view.Lines
                .Select(line => (Line: line, Task: taskOf(line.Id)))
                .Where(x => x.Task.HasValue && AddedByYou(x.Task.Value))
                // Days before today; a task stamped later than the clock (another machine's clock, a hand edit) is today's.
                .Select(x => (x.Line, Created: x.Task.Value.Created, Ago: Math.Max(0, today.DayNumber - DayOf(x.Task.Value.Created, zone).DayNumber)))
                .Where(x => x.Ago < Days)
                // Stable, so two tasks made in the same instant keep the order the other tabs give them.
                .OrderByDescending(x => x.Created)
                .Select(x => x.Line with { Tab = InboxTab.Recent, Section = SectionOf(x.Ago), Nested = false, Group = null })
                .ToArray(),
        };
    }

    /// <summary>
    /// Whether the task counts as one Petre added (see the header): every task but one a Claude session filed from its own
    /// work (TaskItem.FiledBySession).
    /// </summary>
    public static bool AddedByYou(TaskItem task) => !task.FiledBySession;

    // The day's caption: added today, yesterday, or earlier in the week.
    static InboxSection SectionOf(int daysAgo) => daysAgo switch
    {
        0 => InboxSection.AddedToday,
        1 => InboxSection.AddedYesterday,
        _ => InboxSection.AddedEarlier,
    };

    // The calendar day a time falls on in the zone.
    static DateOnly DayOf(DateTimeOffset at, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);
}
