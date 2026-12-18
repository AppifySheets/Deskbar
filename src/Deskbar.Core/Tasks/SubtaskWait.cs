namespace Deskbar.Core.Tasks;

// A PARENT WAITS FOR ITS SUBTASKS (Deskbar task a23a93e4, 2026-12-03). Petre: "task can't be completed if it's waiting for
// its children to be completed; completing all children should nudge a task".
//
// Before this a parent's session could run `task done` while its subtasks were still being worked on: the parent turned
// Done ("Finished. Waits for its open subtasks", TaskViews.FinishedWaitsForSubtasks) with part of its work still open, and
// nothing came back to it once that part was finished. Closing such a parent was already refused (TaskBoard.Close, task
// 842e1ba4), so Petre was left with a "finished" task he could not close and nobody looking at the whole once the pieces
// were in. Two rules, both here so they read as one:
//
//   * DONE WAITS. A session's `task done` (TaskBoard.MarkDone) on a parent with an UNFINISHED subtask is refused, naming
//     what is left (Refusal). TaskService.MarkDone then marks the parent as waiting (TaskItem.WaitsForSubtasks) and sets its
//     status line to Line, so Petre sees why it is still in progress. While it waits (Waits) StalledTasks does not ask it
//     and the Stop hook does not send it the parked nudge: its session is quiet on purpose, and asking it what it waits on
//     would only wake it to say "my subtasks" again, or worse, to hand the parent to Petre with `task ask`. The mark, not
//     the line, says it waits: a session may rewrite its line at any time. A recurring task is not held: its Done ends a
//     run, not the work (TaskBoard.MarkDone's header), and holding it would keep it from sleeping until its next run.
//   * THE LAST ONE NUDGES. When a parent's last unfinished subtask becomes finished, the parent's session is woken
//     (NowFinished, sent by TaskService.Commit on the watch's quiet road, CommentWaker) to look over the whole piece of work
//     and finish it: `task done`, `task ask`, or carry on with what is left. For every parent, not only one that tried Done
//     first: the parent's session may have stopped before saying anything, and its subtasks being in is news either way.
//     A parent that waits is woken too when its last unfinished subtask is deleted or moved away, since it was promised a
//     wake. Not a recurring parent (it sleeps until its next run) and not one Petre snoozed (it comes back when he said).
//   * A SUBTASK IN FLIGHT IS WAITED ON TOO, refused Done or not (Deskbar task 9169f018, report #79). A parent's session
//     often never runs `task done` while its subtasks work: it sets a status line ("waiting on 454ab4cf") and stops. Then
//     only the refused-Done mark said it waits, so StalledTasks asked it every 15 minutes, and each ask woke the session
//     only to write the same line again. So a parent with an unfinished subtask that is being worked on (InFlight: a live
//     session on it, or its start or resume waiting in the queue) waits as well. A subtask nobody works on (in the backlog
//     with no session, or whose session ended) does not count: then the parent, or Petre, has to get it going, and the
//     usual ask is right. The wake when the last one finishes needs nothing new: NowFinished already wakes every parent
//     whose subtasks finished, not only one that tried Done.
//
// FINISHED MEANS DONE OR CLOSED, not closed only. A subtask's session marks Done after its merge and deploy (the briefing's
// order), so its work is in; Petre's close is the last step of the family, not something the parent should wait on. If it
// waited for closes, Petre would close every subtask, wait for the parent's session to wake and mark Done, and only then
// close the parent: a round trip through him for nothing. A subtask waiting on Petre, in progress or in the backlog is
// unfinished, so the parent keeps waiting for it.
//
// A RECURRING SUBTASK IS NOT WAITED ON (Deskbar task 10ba2fd2). It is never finished: between runs it goes back to the
// backlog (RecurringRunner), never Done or closed. Counted as unfinished, it refused its non-recurring parent's Done for
// good, the promised wake never came, and Waits stayed true, so StalledTasks never asked that parent again. Its runs are
// not a piece of the parent's work that comes in once: they go on on their own clock after the parent is finished. So
// Unfinished leaves it out, and every rule above (HoldsDone, Waits, NowFinished) follows from that. Pickup's sibling rule,
// TaskPickup.EarlierSiblingOpen, had the same flaw (Deskbar task a9e0a070, Deskbar PR 1365).
public static class SubtaskWait
{
    /// <summary>The status line a parent refused its Done gets, and the mark that keeps StalledTasks from asking it.</summary>
    public const string Line = "Waits for its subtasks to finish";

    // The pipe's shim as the briefing names it (SessionBriefing's own Shim is private to it).
    const string Shim = "deskbar.cmd";

    // How much of a subtask's title the refusal and the nudge quote, so a long pasted title does not fill the reply.
    const int TitleLength = 60;

    /// <summary>A subtask whose work is in: Done (its session finished) or closed (see the header).</summary>
    public static bool Finished(TaskItem task) => !task.IsOpen || task.Status == TaskStatus.Done;

    /// <summary>
    /// The task's subtasks that are not finished yet, in board order. A recurring subtask is never among them (see the
    /// header): it never finishes, so waiting for it would hold the parent for good. Nor is an evergreen one (Deskbar
    /// task 8e5b3ab2), for the same reason: both are TaskItem.NeverFinishes.
    /// </summary>
    public static IReadOnlyList<TaskItem> Unfinished(TaskBoard board, Guid parent) =>
        board.Tasks.Where(t => t.ParentId == parent && !t.NeverFinishes && !Finished(t)).ToArray();

    /// <summary>
    /// Whether the board refuses this task's Done for its subtasks (TaskBoard.MarkDone): it is open, not Done already, not
    /// recurring or evergreen (see the header, TaskItem.NeverFinishes), and one of its subtasks is unfinished.
    /// </summary>
    public static bool HoldsDone(TaskBoard board, Guid id) =>
        board.Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true, NeverFinishes: false } task
        && task.Status != TaskStatus.Done
        // A batch's session built its subtasks itself, so its Done finishes them instead (TaskItem.Batch, task efab8102).
        && !task.Batch
        && Unfinished(board, id).Count > 0;

    /// <summary>
    /// Whether a subtask is being worked on (task 9169f018, the header): unfinished, and it has a live session, or its start
    /// or resume waits in the queue (the line Deskbar writes for it, the same lines `task list --waiting` reads: the usage
    /// pace's "Waits to start:"/"Waits to resume:", and a carry-on waiting for its turn). A live session that ended its turn
    /// waiting on Petre counts too: the subtask is still unfinished, and asking the parent would not move it.
    /// </summary>
    public static bool InFlight(TaskItem task) =>
        !Finished(task)
        && (task.HasLiveSession
            || UsagePace.WaitReason(task.StatusLine).HasValue
            || CarryOnWait.HeldBy(task.StatusLine, CarryOnHold.Turn));

    /// <summary>
    /// Whether the task waits for its subtasks on purpose: it is open and not Done, and either its Done was refused
    /// (<see cref="TaskItem.WaitsForSubtasks"/>) while one of its subtasks is still unfinished, or one of its subtasks is in
    /// flight (<see cref="InFlight"/>, task 9169f018). StalledTasks neither asks nor hands back such a task, and the Stop
    /// hook does not send it the parked nudge. Once no subtask holds it, it is under the usual rules again.
    /// </summary>
    public static bool Waits(TaskBoard board, TaskItem task) =>
        // An evergreen parent never waits (TaskItem.NeverFinishes, Deskbar task 8e5b3ab2); a recurring one is between runs.
        task is { IsOpen: true, Evergreen: false } && task.Status != TaskStatus.Done
        && Unfinished(board, task.Id) is var unfinished && unfinished.Count > 0
        && (task.WaitsForSubtasks || unfinished.Any(InFlight));

    /// <summary>What `task done` answers a parent with unfinished subtasks: what is left, and what to do meanwhile.</summary>
    public static string Refusal(IReadOnlyList<TaskItem> unfinished) =>
        $"Not done yet: {Named(unfinished)} {(unfinished.Count == 1 ? "is" : "are")} not finished. "
        + $"Deskbar set this task's status line to \"{Line}\" and wakes this session once the last one is done or closed. "
        + "End your turn now, unless there is other work on this task to do meanwhile."
        + Helpers(unfinished);

    // HELPERS ARE THE STARTER'S TO STOP (Deskbar task 2cac9192, TaskItem.IsHelper). A session this one started with
    // `claude --bg` is one of its unfinished subtasks until its process ends, and an idle background session keeps its
    // process for hours, so waiting alone would hold the Done for good. Each is named with the command that ends it; its
    // helper closes by itself once it has (TaskService.HelpersEnded), and the wake above follows.
    static string Helpers(IReadOnlyList<TaskItem> unfinished) =>
        unfinished.Where(t => t.IsHelper).SelectMany(t => t.Sessions.OrderByDescending(s => s.Joined).Take(1)).ToArray() is { Length: > 0 } started
            ? " Sessions this one started run on as helper subtasks: stop each with "
              + string.Join(", ", started.Select(s => $"`claude stop {s.Id[..Math.Min(8, s.Id.Length)]}`"))
              + " once you are done with it, and Deskbar closes its helper."
            : "";

    /// <summary>
    /// The parents whose last unfinished subtask became finished between <paramref name="before"/> and
    /// <paramref name="after"/>: open and not Done, not recurring and not snoozed (see the header), with a session to wake,
    /// no unfinished subtask left, and either at least one subtask that was unfinished under it before and is finished now,
    /// or a refused Done waiting for exactly this (<see cref="TaskItem.WaitsForSubtasks"/>). The first part keeps a subtask
    /// moved out or deleted from waking a parent that never asked to wait: no work finished.
    /// </summary>
    // A parent waiting on others (Deskbar-reports #137, IsSettled) is not woken: the colleague has its next move, and the
    // wake's join would end the wait.
    public static IReadOnlyList<TaskItem> NowFinished(TaskBoard before, TaskBoard after) =>
        ReferenceEquals(before, after) ? []
        : after.Tasks
            // Not an evergreen parent either (Deskbar task 8e5b3ab2): the wake tells it to run task done, which it never may.
            .Where(p => p.IsOpen && !p.Status.IsSettled() && !p.NeverFinishes && !p.IsSnoozed && p.Sessions.Count > 0
                && Unfinished(before, p.Id).Count > 0 && Unfinished(after, p.Id).Count == 0
                && (p.WaitsForSubtasks
                    // A helper's close is its session ending (Deskbar task 2cac9192), not work finished: it wakes only a
                    // parent that asked to wait (above), never one in the middle of its own work.
                    || Unfinished(before, p.Id).Any(was => !was.IsHelper && after.Tasks.Any(t => t.Id == was.Id && t.ParentId == p.Id && Finished(t)))))
            .ToArray();

    /// <summary>What the parent's session reads when its last subtask is finished (sent as a watch nudge).</summary>
    public static string Nudge(TaskBoard board, TaskItem parent) =>
        $"every subtask of this task is finished now: {Listed(board.Tasks.Where(t => t.ParentId == parent.Id).ToArray())}. "
        + "Look over the whole piece of work. If it is finished (merged and deployed, or nothing to deploy), "
        + $"run {Shim} task done --session <your session id>; if the next move is the user's, {Shim} task ask; otherwise "
        + "carry on with what is left and set the status line.";

    // "subtask \"A\"" or "subtasks \"A\" and 2 more".
    static string Named(IReadOnlyList<TaskItem> tasks) =>
        tasks.Count == 1 ? $"its subtask {Quoted(tasks[0])}"
        : $"its subtasks {Quoted(tasks[0])} and {tasks.Count - 1} more";

    // Each subtask with how it finished: "\"A\" (done), \"B\" (closed), \"C\" (recurring)". A recurring one is open and
    // not Done between runs, so "done" would be wrong for it; it is listed as recurring, not waited on (the header).
    static string Listed(IReadOnlyList<TaskItem> tasks) =>
        string.Join(", ", tasks.Select(t => $"{Quoted(t)} ({(t.Repeat.HasValue && t.IsOpen ? "recurring" : t.Evergreen && t.IsOpen ? "evergreen" : t.IsOpen ? "done" : "closed")})"));

    static string Quoted(TaskItem task) =>
        task.Title.Split('\n', 2)[0].Trim() is var first && first.Length > TitleLength
            ? $"\"{first[..TitleLength].TrimEnd()}…\" ({task.Id.ToString()[..8]})"
            : $"\"{first}\" ({task.Id.ToString()[..8]})";
}
