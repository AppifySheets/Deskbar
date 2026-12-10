using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHERE A THREAD THE CLAUDE INBOX TAKES GOES (part 2 of the PR comment watch, docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md,
// "The flow" steps 8 and 9; plan docs/superpowers/plans/2026-12-10-pr-comment-inbox.md, Task 4). ClaudeInbox asks this
// once per thread it takes, with the thread's lower-case "owner/repo", and hands the answer to TaskService.TakeThread (the
// workspace the task is filed in) and to its start delegate (the folder its capped session runs in).
//
// IN THIS ORDER:
//   1. A workspace whose own Folder is a clone of the repository (WorkspaceHome.FolderRepo, read through GitOrigin by the
//      app, as the misfiled-task offer reads it) gives the workspace, and its folder when that folder still exists. The
//      first such workspace in the list wins, the same order the bar shows them in.
//   2. Otherwise the newest session on the board, on any task, open or closed, whose folder's checkout (ClaudeStart.RepoOf,
//      so a session in a worktree counts as its main clone: the worktree is one topic's and may be gone) still exists and
//      has the repository as its origin. It gives that checkout as the folder and that session's task's workspace.
//   3. Otherwise neither: the task is made for the person, not for Claude, and nothing starts (spec step 9).
// Repositories compare case-insensitively: GitHub treats "Owner/Repo" and "owner/repo" as one, and the inbox hands in
// lower case while a git remote keeps whatever case it was cloned with.
//
// COST: step 2 reads each distinct checkout's git config at most once per call (GitOrigin.OfFolder reads files), newest
// first, and stops at the first match. The inbox places a thread only on the tick it takes it, which is rare, so the app
// hands in GitOrigin.OfFolder with no cache. Pure apart from the two delegates, so the tests hand in a dictionary and a set.
public static class InboxPlacement
{
    /// <summary>
    /// The workspace and local clone for <paramref name="repo"/> ("owner/repo", any case), by the order above.
    /// </summary>
    /// <param name="homes">The workspaces as the misfiled-task offer sees them (App.MoveOfferHomes), in the bar's order.</param>
    /// <param name="board">The task board, for its sessions' folders and their tasks' workspaces.</param>
    /// <param name="originOf">The GitHub "owner/repo" a folder's git origin names (GitOrigin.OfFolder), or None.</param>
    /// <param name="exists">Whether a folder exists on this PC (Directory.Exists).</param>
    // A DEAD NETWORK DRIVE MUST NOT STALL THE UI THREAD (review of Task 4): the inbox places a thread on the UI thread, and
    // Directory.Exists or a git config read on a mapped drive whose server is gone can block for tens of seconds. So a
    // candidate folder is first checked cheaply: a UNC path (\\server\share) is skipped outright, as it is not a place a
    // clone is expected, and a folder on a drive that is not ready (DriveInfo.IsReady, answered from the local drive
    // table without touching the share's files) is skipped too. The app composes this into the `exists` it hands to Place
    // (App.Inbox.cs), so Place itself stays pure for the tests. Anything unparseable counts as unreachable.
    // A drive that is "ready" but is a disconnected network mapping can still be slow; that remaining risk is accepted.
    public static bool Reachable(string folder, Func<string, bool>? driveReady = null) =>
        !folder.StartsWith(@"\\", StringComparison.Ordinal)
        && Result.Try(() => (driveReady ?? (root => new DriveInfo(root).IsReady))(Path.GetPathRoot(folder) ?? ""), _ => "unreachable")
            .GetValueOrDefault(false);

    public static InboxPlace Place(string repo, IReadOnlyList<WorkspaceHome> homes, TaskBoard board,
        Func<string, Maybe<string>> originOf, Func<string, bool> exists) =>
        homes.FirstOrDefault(home => home.FolderRepo.Map(r => Same(r, repo)).GetValueOrDefault(false)) is { } home
            ? new InboxPlace(home.Id, home.FolderRoot.Where(exists))
            : FromSessions(repo, board, originOf, exists);

    // Step 2: every session of every task, newest first, by its checkout; a checkout counts once, at its newest session,
    // so a busy clone's git config is read once however many sessions ran there.
    static InboxPlace FromSessions(string repo, TaskBoard board, Func<string, Maybe<string>> originOf, Func<string, bool> exists) =>
        board.Tasks
            .SelectMany(task => task.Sessions.Select(session => (Task: task, Session: session)))
            .Where(s => !string.IsNullOrWhiteSpace(s.Session.Folder))
            .OrderByDescending(s => s.Session.Joined)
            .Select(s => (s.Task, Root: MisfiledTasks.FolderKey(s.Session.Folder)))
            .DistinctBy(s => s.Root, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(s => exists(s.Root) && originOf(s.Root).Map(r => Same(r, repo)).GetValueOrDefault(false)) is { Task: not null } found
            ? new InboxPlace(found.Task.WorkspaceId, found.Root)
            : new InboxPlace(Maybe<Guid>.None, Maybe<string>.None);

    static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
