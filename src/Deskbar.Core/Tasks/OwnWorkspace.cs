using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A TASK'S OWN WORKSPACE (Deskbar task 683b662c, layer 2 of 3 against crowded workspaces, parent task bfbda720). Petre's
// screenshot had most of one workspace's row taken by the windows of a single task: its page, its worktree's VS Code and
// the browser its session opened. He picked B from the mockup ("you ask, bar offers at 3"):
//   - "Own workspace" on a task's line menu, and `task own-workspace <id>`, make a throwaway workspace right below the
//     task's workspace, in its group, named after the task, and move the task's own windows in (App.OwnWorkspaces).
//   - Once a task has OfferAt windows of its own and no own workspace, its bar line shows a chip offering one. The chip's
//     x hides the offer for that task. Nothing moves until he clicks.
//   - Not automatic: a desktop per busy task would flood Win+Ctrl+Tab, the very crowding this work is against.
// The rules that need no windows live here, so they are read in one place and tested without the app.
//
// A TASK'S OWN WINDOWS, which the count and the move both mean: its page (the task window), the VS Code window on each of
// its live sessions' folders, and the windows its sessions moved with `deskbar move` (WorkspaceManager.NoteTaskWindow).
// A browser window Petre opened by hand is not the task's and stays with the workspace it is on. Parking (layer 1, task
// 878ffef8) is not built yet; when it is, a parked window must not count toward OfferAt (the brief of this task).
public static class OwnWorkspace
{
    /// <summary>
    /// How many windows of its own a task has before its bar line offers it a workspace of its own (the mockup's 3:
    /// the task's page, its worktree's VS Code and the browser its session opened, the case in Petre's screenshot).
    /// Fixed, not a setting: the mockup asked whether it should be one and the pick did not ask for it.
    /// </summary>
    public const int OfferAt = 3;

    /// <summary>
    /// Whether the bar line of <paramref name="task"/> offers it a workspace of its own: an open task with
    /// <paramref name="ownWindows"/> of at least <see cref="OfferAt"/>, no own workspace that still exists and an offer
    /// not hidden (the chip's x, or an own workspace that went away by hand, TaskItem.OwnWorkspaceOfferHidden).
    /// </summary>
    public static bool Offers(TaskItem task, int ownWindows, Func<Guid, bool> workspaceExists) =>
        task.IsOpen && !task.OwnWorkspaceOfferHidden && Live(task, workspaceExists).HasNoValue && ownWindows >= OfferAt;

    /// <summary>
    /// The task's own workspace while it still exists, else None: a workspace emptied by hand goes as any throwaway does
    /// (WorkspaceManager.RemoveEmptiedBreakOuts), and the task then shares its workspace's row again.
    /// </summary>
    public static Maybe<Guid> Live(TaskItem task, Func<Guid, bool> workspaceExists) =>
        task.OwnWorkspace.Where(workspaceExists);

    /// <summary>
    /// Where a session's `deskbar move` into <paramref name="target"/> goes instead (RemoteControl.Move): the task's own
    /// workspace, when the caller's task has one that still exists and the move names the task's own workspace's home,
    /// the task's workspace. A move to any other workspace is the session's to make and goes where it said.
    /// </summary>
    public static Maybe<Guid> Redirect(TaskItem task, Guid target, Func<Guid, bool> workspaceExists) =>
        task.WorkspaceId.HasValue && task.WorkspaceId.Value == target ? Live(task, workspaceExists) : Maybe<Guid>.None;

    /// <summary>The words of the line menu item and its tooltip.</summary>
    public const string MenuText = "Own workspace";

    /// <summary>The words of the bar line's offer chip, given the count of the task's own windows.</summary>
    public static string OfferText(int ownWindows) => $"{ownWindows} windows · own workspace";
}
