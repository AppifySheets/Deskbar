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
//
// FINISHED MEANS DONE OR CLOSED, not closed only. A subtask's session marks Done after its merge and deploy (the briefing's
// order), so its work is in; Petre's close is the last step of the family, not something the parent should wait on. If it
// waited for closes, Petre would close every subtask, wait for the parent's session to wake and mark Done, and only then
// close the parent: a round trip through him for nothing. A subtask waiting on Petre, in progress or in the backlog is
// unfinished, so the parent keeps waiting for it.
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

    /// <summary>The task's subtasks that are not finished yet, in board order.</summary>
    public static IReadOnlyList<TaskItem> Unfinished(TaskBoard board, Guid parent) =>
        board.Tasks.Where(t => t.ParentId == parent && !Finished(t)).ToArray();

    /// <summary>
    /// Whether the board refuses this task's Done for its subtasks (TaskBoard.MarkDone): it is open, not Done already, not
    /// recurring (see the header), and one of its subtasks is unfinished.
    /// </summary>
    public static bool HoldsDone(TaskBoard board, Guid id) =>
        board.Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true, Repeat.HasValue: false } task
        && task.Status != TaskStatus.Done
        // A batch's session built its subtasks itself, so its Done finishes them instead (TaskItem.Batch, task efab8102).
        && !task.Batch
        && Unfinished(board, id).Count > 0;

    /// <summary>
    /// Whether the task waits for its subtasks on purpose: its Done was refused (<see cref="TaskItem.WaitsForSubtasks"/>),
    /// it is not Done, and one of its subtasks is still unfinished. StalledTasks neither asks nor hands back such a task,
    /// and the Stop hook does not send it the parked nudge. Once its last subtask is finished it is under the usual rules
    /// again.
    /// </summary>
    public static bool Waits(TaskBoard board, TaskItem task) =>
        task is { IsOpen: true, WaitsForSubtasks: true } && task.Status != TaskStatus.Done && Unfinished(board, task.Id).Count > 0;

    /// <summary>What `task done` answers a parent with unfinished subtasks: what is left, and what to do meanwhile.</summary>
    public static string Refusal(IReadOnlyList<TaskItem> unfinished) =>
        $"Not done yet: {Named(unfinished)} {(unfinished.Count == 1 ? "is" : "are")} not finished. "
        + $"Deskbar set this task's status line to \"{Line}\" and wakes this session once the last one is done or closed. "
        + "End your turn now, unless there is other work on this task to do meanwhile.";

    /// <summary>
    /// The parents whose last unfinished subtask became finished between <paramref name="before"/> and
    /// <paramref name="after"/>: open and not Done, not recurring and not snoozed (see the header), with a session to wake,
    /// no unfinished subtask left, and either at least one subtask that was unfinished under it before and is finished now,
    /// or a refused Done waiting for exactly this (<see cref="TaskItem.WaitsForSubtasks"/>). The first part keeps a subtask
    /// moved out or deleted from waking a parent that never asked to wait: no work finished.
    /// </summary>
    public static IReadOnlyList<TaskItem> NowFinished(TaskBoard before, TaskBoard after) =>
        ReferenceEquals(before, after) ? []
        : after.Tasks
            .Where(p => p.IsOpen && p.Status != TaskStatus.Done && !p.Repeat.HasValue && !p.IsSnoozed && p.Sessions.Count > 0
                && Unfinished(before, p.Id).Count > 0 && Unfinished(after, p.Id).Count == 0
                && (p.WaitsForSubtasks
                    || Unfinished(before, p.Id).Any(was => after.Tasks.Any(t => t.Id == was.Id && t.ParentId == p.Id && Finished(t)))))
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

    // Each subtask with how it finished: "\"A\" (done), \"B\" (closed)".
    static string Listed(IReadOnlyList<TaskItem> tasks) =>
        string.Join(", ", tasks.Select(t => $"{Quoted(t)} ({(t.IsOpen ? "done" : "closed")})"));

    static string Quoted(TaskItem task) =>
        task.Title.Split('\n', 2)[0].Trim() is var first && first.Length > TitleLength
            ? $"\"{first[..TitleLength].TrimEnd()}…\" ({task.Id.ToString()[..8]})"
            : $"\"{first}\" ({task.Id.ToString()[..8]})";
}
