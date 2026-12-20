namespace Deskbar.Core.Tasks;

// PARK TASK WINDOWS THAT DON'T NEED YOU (Deskbar task 878ffef8, layer 1 of 3 against crowded workspaces; the order Petre
// agreed on task bfbda720: park first, then a task's own workspace on request, then spill-over past a limit).
//
// In his screenshot most of the iam.ge row on the bar was task windows (TaskDetailWindow), each kept open long after its
// task last needed him. So a task window whose task does not need him now leaves its workspace for that workspace
// group's Parked workspace (WorkspaceManager.Parking.cs), and comes back to the workspace it left when the task asks him
// something. He picked moving over closing on the mockup (a closed window loses a half-typed reply, pasted pictures and
// its scroll, which live only in the window), and one Parked workspace per GROUP over one shared by all: "iam.ge group
// gets one, deskbar another".
//
// This file is the rule alone, so it can be tested without a window: given a task and what the window can say about
// itself, whether it stays, parks or comes back. TasksBoard asks it for every open task window on each redraw of the
// board and once a minute, and does the moving.
//
// WHEN A WINDOW PARKS. Every one of these holds:
//   - the task does not need him: it is not waiting on him and its session is not stuck on a permission card of his
//     (the board passes that as `asksYou`, from the line's Inbox mark), or it is snoozed (a snoozed task asked to be left alone even
//     with a question on it). A Closed task's window closes instead (TasksBoard.CloseTaskWindow), so it never parks;
//   - he is not using the window: it is not the active window, and nobody has touched it for ParkAfter. Without the
//     wait, answering a question would send the window away the moment Claude picked the reply up and started working,
//     while he was still reading;
//   - nothing in it would be lost to a move he did not see: no unsent words, pictures or files in its reply box and no
//     editor open. Moving keeps them, but he would come back to the workspace and find his reply gone from where he
//     left it;
//   - it is not on a Parked workspace already (TasksBoard also checks it is on a named workspace at all).
//
// WHEN IT COMES BACK. Only a window that is on a Parked workspace, and only when its task waits on him and is not
// snoozed, or has been closed. A window he moved somewhere himself is not on a Parked workspace, so it is left where he put it.
public enum ParkMove
{
    /// <summary>Nothing to do: the window stays where it is.</summary>
    Stay,

    /// <summary>The task does not need Petre now: the window goes to its group's Parked workspace.</summary>
    Park,

    /// <summary>The task waits on Petre again: the parked window goes back to the workspace it left.</summary>
    Return,
}

/// <summary>
/// Whether a task window stays, parks or comes back (see the header). Pure: the window's own facts come in as arguments.
/// </summary>
public static class TaskWindowParking
{
    /// <summary>
    /// How long a window must go untouched before it may park (see WHEN A WINDOW PARKS). Ten minutes, the figure on the
    /// mockup Petre picked from.
    /// </summary>
    public static readonly TimeSpan ParkAfter = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Whether the task needs Petre now: it waits on him, or <paramref name="asksYou"/> (its session waits on a click of
    /// his while the task still counts as working), and it is not snoozed.
    /// </summary>
    public static bool NeedsYou(TaskItem task, bool asksYou) =>
        (task.Status == TaskStatus.WaitingOnYou || asksYou) && !task.IsSnoozed;

    /// <summary>
    /// What to do with one task window (see the header).
    /// </summary>
    /// <param name="task">The window's task as the board has it now.</param>
    /// <param name="asksYou">Whether its line asks Petre something although its status is not "waiting on you" (a
    /// permission card in front of a working session).</param>
    /// <param name="onParked">Whether the window is on a Parked workspace now.</param>
    /// <param name="isActive">Whether the window is the active (foreground) window.</param>
    /// <param name="hasUnsent">Whether its reply box holds anything unsent, or an editor is open in it.</param>
    /// <param name="lastTouched">When it was last opened, activated or left.</param>
    /// <param name="now">The time now.</param>
    public static ParkMove Decide(TaskItem task, bool asksYou, bool onParked, bool isActive, bool hasUnsent,
        DateTimeOffset lastTouched, DateTimeOffset now) =>
        // A Closed task's parked window comes back rather than keep its Parked workspace alive (review of task 878ffef8):
        // only a close pressed in the window closes it, so one closed from the panel or the bar would wait there for good.
        task.Status == TaskStatus.Closed ? (onParked ? ParkMove.Return : ParkMove.Stay)
        : onParked ? (NeedsYou(task, asksYou) ? ParkMove.Return : ParkMove.Stay)
        : !NeedsYou(task, asksYou) && !isActive && !hasUnsent && now - lastTouched >= ParkAfter ? ParkMove.Park
        : ParkMove.Stay;
}
