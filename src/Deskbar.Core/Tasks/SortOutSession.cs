using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>
/// The sort-out session: a short Claude session started for a task flagged <see cref="TaskItem.SortingOut"/> (the add
/// boxes' "Sort it out" target). It files the task into the right workspace and repo, then hands it back. Design:
/// docs/superpowers/specs/2026-12-12-intake-session-design.md.
/// </summary>
public static class SortOutSession
{
    /// <summary>The session's folder name under the state directory.</summary>
    public const string FolderName = "sort-out";

    /// <summary>The model the session runs on: sorting a task out is a small job.</summary>
    public const string Model = "sonnet";

    // Like the manager, it lives under the state directory (so DESKBAR_APPDATA moves it too), which keeps its cwd out of
    // every repo and lets its sessions be told apart from the user's by folder alone.
    public static string FolderIn(string stateDir) => Path.Combine(stateDir, FolderName);

    // Compared by ClaudeStart.FolderKey (slashes and trailing separators trimmed) and without regard to case, so the folder
    // a hook or the pipe reports matches however Windows or the client spelled it. Forward slashes are folded to
    // backslashes first, because FolderKey only trims them.
    public static bool IsSortOutFolder(string stateDir, string folder) => InFolder(FolderIn(stateDir), folder);

    /// <summary>
    /// The same test against the sort-out folder itself, as the pipe knows it (TaskSessionCommands.SortOutFolder). An empty
    /// <paramref name="sortOutFolder"/> means no sort-out folder is known and matches nothing, and so does an empty folder.
    /// </summary>
    public static bool InFolder(string sortOutFolder, string? folder) =>
        sortOutFolder.Length > 0 && !string.IsNullOrEmpty(folder)
        && string.Equals(Key(sortOutFolder), Key(folder), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a failed sort-out start takes the task's SortingOut flag back (ClaudeTaskActions.StartSortOut). Yes for a
    /// real failure, so triage is not left skipping a task no session will sort out. No for the two "failures" that say
    /// the session DID start: one waiting on a question at its start (WaitingAtStart) and one Claude Code only listed late,
    /// which joins the task when it shows up (LateListing). That session is the sort-out session, and clearing the flag
    /// under it would get its `task hand-off` refused (TaskBoard.HandingOff) and let triage take the task.
    /// </summary>
    public static bool StartErrorTakesFlagBack(string error) => !WaitingAtStart.Says(error) && !LateListing.Says(error);

    /// <summary>
    /// Whether a task's line menu offers "Sort it out again" (ClaudeTaskActions.StartSortOut on an existing task): an open,
    /// unfinished task on no workspace, typically one whose sort-out session ended without a hand-off (spec step 9) or whose
    /// start failed. Never while a session that is NOT the sort-out session is live on it: StartSortOut flags the task, and
    /// that ordinary session would then be briefed as a sort-out session on its next prompt and could hand the task off. So
    /// a live session is allowed only when the task is already flagged, where the live session is the sort-out session
    /// itself (asked to sort out again, say because it stalled). A task with a workspace has been filed already; moving it
    /// is "Move to workspace…", not a sort-out.
    /// </summary>
    public static bool CanSortOutAgain(TaskItem task) =>
        task.IsOpen && task.Status != TaskStatus.Done && task.WorkspaceId.HasNoValue && (task.SortingOut || !task.HasLiveSession);

    /// <summary>
    /// The line menus' words for that item (the bar's and the tasks panel's): "Sort it out" on a task no session ever
    /// joined (a plain note on no workspace, which was never sorted out, so "again" would be untrue), "Sort it out again"
    /// on one that had a session, typically the sort-out session that ended without a hand-off. None where
    /// <see cref="CanSortOutAgain"/> does not offer the item at all.
    /// </summary>
    public static Maybe<string> MenuText(TaskItem task) =>
        !CanSortOutAgain(task) ? Maybe<string>.None
        : task.Sessions.Count == 0 ? SortItOutText
        : SortItOutAgainText;

    /// <summary>The line menus' item on a task no session ever joined (see <see cref="MenuText"/>).</summary>
    public const string SortItOutText = "Sort it out";

    /// <summary>The line menus' item on a task that had a session (see <see cref="MenuText"/>).</summary>
    public const string SortItOutAgainText = "Sort it out again";

    static string Key(string folder) => ClaudeStart.FolderKey(folder.Replace('/', '\\'));
}
