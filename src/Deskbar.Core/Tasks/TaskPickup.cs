using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// PICKUP: DESKBAR STARTS CLAUDE'S BACKLOG BY ITSELF (Deskbar task 54139aa1, 2026-12-05 to 12-07).
//
// Until this, nothing started a task nobody clicked for: a task a session filed (`task later`, `task add --session`,
// `task subtask --no-start`), one the user assigned to Claude, or one the triage sorted, all sat in the backlog as "Claude's.
// Not started yet" until the user or the manager ran `task start`. Petre: "shouldn't those tasks get started automatically
// by deskbar if there's resources available", then "i think backlog tasks should start on their own".
//
// What he decided, question by question on the task:
//   * WHOSE TASKS. Every task assigned to Claude, whoever filed it. Never a note of his ("my tasks are notes, not tasks,
//     let's differentiate"): a task assigned to him is his personal reminder (treat hernia, a declaration), which no
//     session can do. He assigns one to Claude, or clicks Start, to hand it over.
//   * NO LIMIT ON WHAT WAITS ON HIM. A cap on how many picked-up tasks may wait on his answer was offered and turned down
//     ("let my list of things to answer run away", "no limit"). What holds pickup back is what holds every start nobody
//     clicked for: the usage pace, the 85% reserve, a busy machine (both through the pace), a dead login and the cap on
//     running sessions (ClaudeSessions.ReleaseStarts' loop condition). Pickup goes only when a start would go at once,
//     so it never fills the start queue with "Waits to start" lines.
//   * THE TASK IT CAME FROM GOES FIRST. In the case that started this (the operator-thread reports, 610c4b07), the filing
//     session went on to fix seven of the nine tasks it had filed itself; starting all nine at once would have put
//     sessions on pages it was changing. So a filed task waits while the task it was filed from is being worked on (in
//     progress, with a live session). The briefing tells that session to say so on a filed task it does itself and finish
//     it (SessionBriefing, `task later`). Petre: "a session that filed a new task and then fixed them all should record it
//     on the task". Once the filer hands back (waiting on him, done or closed), what is left is eligible.
//   * ORDER. Board order (TaskBoard.Pile): quadrant I first, then his order within it. Subtasks of one parent go one at a
//     time, oldest first, since phases filed in order usually depend on each other (the GPH warehouse phases 1a..3c). A
//     duplicate never starts: marking one closes it.
//   * THE OLD BACKLOG JOINS TOO. Each picked-up session is told to check first that the work is still needed (the
//     "Picked up" line in its first message, PickedUpLine), since stale tasks sit among the old ones.
//
// What is left out, each on purpose:
//   * a recurring task: RecurringRunner starts its runs on its schedule;
//   * a subtask of a batch: its parent's session does it (ClaudeTaskActions.Start refuses one);
//   * a snoozed task: the snooze says "not before then";
//   * a task he held ("Held by you"): the hold says "not now" to every start nobody clicked for;
//   * a task whose start already waits in the queue ("Waits to start"): it goes from there;
//   * a subtask made with `task subtask --no-start` (TaskItem.StartsByHand): the briefing has a session add --no-start
//     only when the user asked for the piece to wait;
//   * an investigator's task (the usage and memory investigators keep their own daily cap, model and brief): the App
//     leaves those out (ClaudeSessions.PickUp).
// Which FOLDER it starts in is the App's (ClaudeSessions.PickupFolder): the folder of the task it was filed from first,
// then the task's own one known folder; with several or none it is skipped, and its status line says so.
public static class TaskPickup
{
    /// <summary>
    /// The status line a picked-up task's session is launched with, in its first message only (ClaudeStart.FirstMessage
    /// carries the status line; ClaudeSessions.PickUp never stores it): how the session hears that nobody asked for this
    /// start just now and that it checks first whether the work is still needed.
    /// </summary>
    public const string PickedUpLine = "Picked up by Deskbar: first check it is still needed";

    /// <summary>
    /// The status line on a task pickup cannot start because no one folder is known for it (ClaudeSessions.PickupFolder).
    /// Written only over an empty line; a start, by pickup or by hand, replaces it.
    /// </summary>
    public const string NoFolderLine = "Not picked up: no one folder known, Start it to pick one";

    /// <summary>
    /// The tasks pickup may start now, in the order it starts them (board order, see the header). The App still checks
    /// what only it knows: a start in flight, a running holder, the folder.
    /// </summary>
    public static IEnumerable<TaskItem> Candidates(TaskBoard board) =>
        board.Pile().Where(task => Eligible(board, task));

    /// <summary>
    /// The start of the line pickup writes on a task it holds back for another task (WaitsLine). A start, by pickup or by
    /// hand, takes it back, as it takes back NoFolderLine (IsPickupLine).
    /// </summary>
    public const string WaitsLinePrefix = "Not picked up yet: waits for ";

    /// <summary>Whether pickup may start <paramref name="task"/> (see the header for each rule).</summary>
    public static bool Eligible(TaskBoard board, TaskItem task) =>
        ReadyOfItself(board, task) && HeldBy(board, task).HasNoValue;

    // Everything in Eligible that the task's own state decides: no other task's work comes into it. A task that passes
    // this and is still not eligible waits for the task HeldBy names.
    static bool ReadyOfItself(TaskBoard board, TaskItem task) =>
        task is { IsOpen: true, Status: TaskStatus.Backlog, IsClaudes: false, IsSnoozed: false, Repeat.HasValue: false, StartsByHand: false }
        && task.Assignee.IsClaude
        && !ReserveStop.HeldByHand(task.StatusLine)
        && !task.StatusLine.StartsWith(UsagePace.StartQueuedLine, StringComparison.Ordinal)
        && board.BatchOf(task.Id).HasNoValue;

    /// <summary>
    /// The task pickup waits for before it starts <paramref name="task"/>, or none: a task it may have been filed from that
    /// is being worked on, else its oldest earlier sibling still open (see the header, "THE TASK IT CAME FROM GOES FIRST"
    /// and "ORDER").
    /// </summary>
    public static Maybe<TaskItem> HeldBy(TaskBoard board, TaskItem task) =>
        Filers(board, task).TryFirst(BeingWorked).Or(() => EarlierSiblingOpen(board, task));

    /// <summary>
    /// SAY WHY IT WAITS (Deskbar task 33dbf200, Petre: "why isn't this started?"). A task held back by HeldBy used to sit
    /// as "Claude's. Not started yet" with an empty status line, so nothing told him that pickup was waiting, or for
    /// what. The case that asked: an iam.ge report task the filing session had linked to the open width sweep as related
    /// (both changed the same portal pages), and the sweep's session ran for an hour while the report sat. The wait
    /// itself is kept on purpose (two sessions on one page is what the rule is there to prevent); only the silence goes.
    ///
    /// The status line pickup wants on <paramref name="task"/> now, or none to leave its line as it is: WaitsLine while
    /// the task is held, and an empty line once the hold lifts (or the task is no longer one pickup would start), but only
    /// over an empty line or one pickup wrote itself, so nothing of the user's or a session's is ever overwritten.
    /// </summary>
    public static Maybe<string> WantedLine(TaskBoard board, TaskItem task) =>
        (task.StatusLine.Length == 0 || task.StatusLine.StartsWith(WaitsLinePrefix, StringComparison.Ordinal))
        && (ReadyOfItself(board, task) ? HeldBy(board, task).Map(WaitsLine).GetValueOrDefault("") : "") is var wanted
        && wanted != task.StatusLine
            ? wanted
            : Maybe<string>.None;

    /// <summary>
    /// The line on a task pickup holds back for <paramref name="holder"/>: whom it waits for, and that a click on Start
    /// goes past the wait (a start by hand does not go through pickup). The holder's title is cut so the line stays short.
    /// </summary>
    public static string WaitsLine(TaskItem holder) =>
        $"{WaitsLinePrefix}\"{(holder.Title.Length <= 40 ? holder.Title : holder.Title[..39].TrimEnd() + "\u2026")}\" to finish; Start goes now";

    /// <summary>
    /// Whether <paramref name="line"/> is one pickup wrote (NoFolderLine or a WaitsLine): every start takes it back, and it
    /// is not part of a session's brief (ClaudeSessions.ClearStartLine and LaunchOnce).
    /// </summary>
    public static bool IsPickupLine(string line) =>
        line == NoFolderLine || line.StartsWith(WaitsLinePrefix, StringComparison.Ordinal);

    /// <summary>
    /// The tasks <paramref name="task"/> may have been filed from: its parent (`task subtask`, `task add --parent`), and the
    /// tasks on its own related list. `task later` links the new task to the session's own task there (TaskBoard.AddNoteFrom),
    /// and a task that never had a session made no other links of its own. The triage may have linked it to a related task
    /// too; that one waits the same way, which only delays it while that task is worked on.
    /// </summary>
    public static IEnumerable<TaskItem> Filers(TaskBoard board, TaskItem task) =>
        (task.ParentId.HasValue ? [task.ParentId.Value] : Array.Empty<Guid>()).Concat(task.Related)
            .Distinct()
            .Select(id => board.Tasks.TryFirst(t => t.Id == id))
            .Where(found => found.HasValue)
            .Select(found => found.Value);

    // Being worked on: in progress with a live session. In progress with every session gone is a task nobody is on (its
    // session ended without handing back), so it holds nothing back.
    static bool BeingWorked(TaskItem task) => task is { Status: TaskStatus.InProgress, HasLiveSession: true };

    // An older sibling under the same parent is still open and not finished: subtasks go one at a time, oldest first.
    // Done counts as finished (it only waits for its release or his close). Only a sibling that is or will be worked on
    // counts (review of the branch): one that has had a session, or one pickup would start but for its turn. An older
    // sibling that is his note, snoozed, held, recurring or left for a start by hand would otherwise hold every later one
    // back for as long as it stays so, with nothing saying why.
    //
    // A RECURRING sibling never counts, even one that has had sessions (Deskbar task a9e0a070). Before, only WouldRun
    // left it out, and that is asked only of a sibling with no session yet; a recurring task's runs give it sessions
    // from the first hour, so `IsClaudes` let it through. It is never Done or closed either (it goes back to the
    // backlog between runs), so it held every later sibling back for good: the iam.ge "Hourly data check overseer"
    // had its recurring "Hourly data check" as its oldest open subtask, and the "Voice message player is too narrow"
    // subtask filed beside it sat as "Claude's. Not started yet" all day. A recurring task is not a phase the next
    // subtask builds on: RecurringRunner runs it on its own clock.
    //
    // The oldest such sibling is the one returned, so the line names the one that goes next (WaitsLine).
    static Maybe<TaskItem> EarlierSiblingOpen(TaskBoard board, TaskItem task) =>
        task.ParentId.HasValue
            ? board.Tasks.Where(sibling => sibling.Id != task.Id
                    && sibling.ParentId == task.ParentId
                    && sibling.IsOpen
                    && sibling.Status != TaskStatus.Done
                    && sibling.Repeat.HasNoValue
                    && (sibling.IsClaudes || WouldRun(sibling))
                    && (sibling.Created, sibling.Id).CompareTo((task.Created, task.Id)) < 0)
                .OrderBy(sibling => sibling.Created).ThenBy(sibling => sibling.Id)
                .TryFirst()
            : Maybe<TaskItem>.None;

    // A task that never had a session and that pickup would start once its turn comes: everything in Eligible but the
    // waits on other tasks.
    static bool WouldRun(TaskItem task) =>
        task is { IsSnoozed: false, Repeat.HasValue: false, StartsByHand: false }
        && task.Assignee.IsClaude
        && !ReserveStop.HeldByHand(task.StatusLine);
}
