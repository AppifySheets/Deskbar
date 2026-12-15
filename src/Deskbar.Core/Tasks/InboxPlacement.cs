using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHERE A THREAD THE CLAUDE INBOX TAKES GOES (part 2 of the PR comment watch, docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md,
// "The flow" steps 8 and 9; plan docs/superpowers/plans/2026-12-10-pr-comment-inbox.md, Task 4). ClaudeInbox asks this
// once per thread it takes, with the thread's repositories (TaskIssueBody.PlacementRepos: the one it is placed by, its own,
// then those its body links), and hands the answer to TaskService.TakeThread (the workspace the task is filed in) and to
// its start delegate (the folder its capped session runs in). The Start a Deskbar task button asks the same, for the
// workspace only (a click starts nothing; Start pressed later offers its own folder pick).
//
// A THREAD ALWAYS GETS A SESSION (Deskbar task 2ee391df, 2026-12-15: "claude sessions should be attached to all changes on
// tasks"). Before it, a thread with no clone found was the person's task with nothing started (spec step 9), and
// BackendAPITasks#4, a tracker repository with no code whose clone no session had ever run in, sat in the backlog while
// three comments arrived with no Claude to read them. Now a folder is found whenever any session ever ran on this board.
//
// IN THIS ORDER, each step over every repository in the list, in the list's order, before the next step:
//   1. A workspace whose own Folder is a clone of the repository (WorkspaceHome.FolderRepo, read through GitOrigin by the
//      app, as the misfiled-task offer reads it) gives the workspace, and its folder when that folder still exists. The
//      first such workspace in the list wins, the same order the bar shows them in.
//   2. The newest session on the board, on any task, open or closed, whose folder's checkout (ClaudeStart.RepoOf, so a
//      session in a worktree counts as its main clone: the worktree is one topic's and may be gone) still exists and has
//      the repository as its origin. It gives that checkout as the folder and that session's task's workspace.
//   Steps 1 and 2 run for the first repository, then both for the second, and so on: the thread's own repository outranks
//   a repository its body only links, whichever of the two steps finds it.
//   3. A clone no session ran in, found BESIDE the checkouts sessions did run in: for each folder that holds a session's
//      checkout or a workspace's folder (E:\repos for E:\repos\Deskbar), that folder\<repository name>, when it exists and
//      its origin is the repository. No workspace: none is known to hold it, and making one (a real virtual desktop) for a
//      thread is not this code's call. This is how BackendAPITasks#4 finds E:\repos\BackendAPITasks.
//   4. Failing all, the folder that holds the newest session's checkout (the user's repos folder, typically), with no
//      workspace and NoClone set, so the session still starts, reads the thread, and clones the repository there or asks.
//   5. Only when no session ever ran on this board and no workspace has a folder: neither, and the task is the person's,
//      with nothing started, as before.
// Repositories compare case-insensitively: GitHub treats "Owner/Repo" and "owner/repo" as one, and the inbox hands in
// lower case while a git remote keeps whatever case it was cloned with.
//
// COST: each distinct folder's git config is read at most once per call (originOf is memoised for the call: GitOrigin.OfFolder
// reads files), whatever the number of repositories, which TaskIssueBody.PlacementRepos caps. The inbox places a thread only
// on the tick it takes it, which is rare, so the app hands in GitOrigin.OfFolder with no cache of its own. Pure apart from
// the two delegates, so the tests hand in a dictionary and a set.
public static class InboxPlacement
{
    /// <summary>
    /// The workspace and local clone for a thread whose repositories are <paramref name="repos"/> ("owner/repo", any case,
    /// in the order to try them), by the order above.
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

    public static InboxPlace Place(IReadOnlyList<string> repos, IReadOnlyList<WorkspaceHome> homes, TaskBoard board,
        Func<string, Maybe<string>> originOf, Func<string, bool> exists)
    {
        // One read of each folder's origin per call, however many repositories and steps ask about it.
        var origins = new Dictionary<string, Maybe<string>>(StringComparer.OrdinalIgnoreCase);
        Maybe<string> Origin(string folder) =>
            origins.TryGetValue(folder, out var known) ? known : origins[folder] = originOf(folder);
        bool CloneOf(string folder, string repo) =>
            exists(folder) && Origin(folder).Map(r => Same(r, repo)).GetValueOrDefault(false);

        var checkouts = Checkouts(board);
        return repos
                   .Select(repo => FromWorkspaces(repo, homes, exists).Or(() => FromSessions(repo, checkouts, CloneOf)))
                   .FirstOrDefault(found => found.HasValue)
                   .Or(() => Beside(repos, homes, checkouts, CloneOf))
                   .Or(() => InReposFolder(repos, checkouts, exists))
                   .GetValueOrDefault(new InboxPlace(Maybe<Guid>.None, Maybe<string>.None));
    }

    // Step 1: the first workspace whose own folder is a clone of the repository.
    static Maybe<InboxPlace> FromWorkspaces(string repo, IReadOnlyList<WorkspaceHome> homes, Func<string, bool> exists) =>
        homes.FirstOrDefault(home => home.FolderRepo.Map(r => Same(r, repo)).GetValueOrDefault(false)) is { } home
            ? new InboxPlace(home.Id, home.FolderRoot.Where(exists))
            : Maybe<InboxPlace>.None;

    // Every session of every task, newest first, by its checkout; a checkout counts once, at its newest session, so a busy
    // clone's git config is read once however many sessions ran there.
    static IReadOnlyList<(TaskItem Task, string Root)> Checkouts(TaskBoard board) =>
        board.Tasks
            .SelectMany(task => task.Sessions.Select(session => (Task: task, Session: session)))
            .Where(s => !string.IsNullOrWhiteSpace(s.Session.Folder))
            .OrderByDescending(s => s.Session.Joined)
            .Select(s => (s.Task, Root: MisfiledTasks.FolderKey(s.Session.Folder)))
            .DistinctBy(s => s.Root, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    // Step 2: the newest session's checkout that is a clone of the repository, with its task's workspace.
    static Maybe<InboxPlace> FromSessions(string repo, IReadOnlyList<(TaskItem Task, string Root)> checkouts, Func<string, string, bool> cloneOf) =>
        checkouts.FirstOrDefault(s => cloneOf(s.Root, repo)) is { Task: not null } found
            ? new InboxPlace(found.Task.WorkspaceId, found.Root)
            : Maybe<InboxPlace>.None;

    // The folders that hold the known checkouts and workspace folders, newest session's first, each once. A drive root has
    // no parent and is skipped.
    static IReadOnlyList<string> Parents(IReadOnlyList<WorkspaceHome> homes, IReadOnlyList<(TaskItem Task, string Root)> checkouts) =>
        checkouts.Select(s => s.Root)
            .Concat(homes.SelectMany(home => home.FolderRoot.ToList()))
            .Select(folder => Path.GetDirectoryName(folder.TrimEnd('\\', '/')))
            .OfType<string>()
            .Where(parent => parent.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    // Step 3: a clone of one of the repositories (in the list's order) under the name GitHub gives it, beside a known checkout.
    static Maybe<InboxPlace> Beside(IReadOnlyList<string> repos, IReadOnlyList<WorkspaceHome> homes,
        IReadOnlyList<(TaskItem Task, string Root)> checkouts, Func<string, string, bool> cloneOf) =>
        repos.SelectMany(repo => Parents(homes, checkouts).Select(parent => (Repo: repo, Folder: Path.Combine(parent, NameOf(repo)))))
            .FirstOrDefault(c => NameOf(c.Repo).Length > 0 && cloneOf(c.Folder, c.Repo)) is { Folder: not null } found
            ? new InboxPlace(Maybe<Guid>.None, found.Folder)
            : Maybe<InboxPlace>.None;

    // Step 4: the folder that holds the newest session's checkout, where the session can clone what it needs. NoClone
    // names the first repository, the one the thread is placed by.
    static Maybe<InboxPlace> InReposFolder(IReadOnlyList<string> repos, IReadOnlyList<(TaskItem Task, string Root)> checkouts,
        Func<string, bool> exists) =>
        Parents([], checkouts).FirstOrDefault(exists) is { } folder
            ? new InboxPlace(Maybe<Guid>.None, folder, repos.FirstOrDefault())
            : Maybe<InboxPlace>.None;

    // "owner/repo" to "repo", the folder name `gh repo clone` and `git clone` give it.
    static string NameOf(string repo) => repo.Trim().Split('/') is [_, var name] ? name : "";

    static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
