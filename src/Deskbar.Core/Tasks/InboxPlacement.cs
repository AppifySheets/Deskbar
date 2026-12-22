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
// THE FOLDER, IN THIS ORDER, each step over every repository in the list, in the list's order, before the next step:
//   1. A workspace whose own Folder is a clone of the repository (WorkspaceHome.FolderRepo, read through GitOrigin by the
//      app, as the misfiled-task offer reads it) gives the workspace, and its folder when that folder still exists. The
//      first such workspace in the list wins, the same order the bar shows them in.
//   2. The newest session on the board, on any task, open or closed, whose folder's checkout (ClaudeStart.RepoOf, so a
//      session in a worktree counts as its main clone: the worktree is one topic's and may be gone) still exists and has
//      the repository as its origin. It gives that checkout as the folder; the workspace is found on its own, below.
//   Steps 1 and 2 run for the first repository, then both for the second, and so on: the thread's own repository outranks
//   a repository its body only links, whichever of the two steps finds it. A linked repository found here still outranks
//   the thread's own clone that only step 3 finds, the order the task asked for: a known checkout, with its workspace and
//   the sessions that ran there, is a better home than a folder nobody worked in.
//   A workspace that matches while its folder is gone (or its drive not ready) keeps the workspace, and the folder comes
//   from the steps below, so it does not stop the session either.
//   3. A clone no session ran in, found BESIDE the clones sessions or workspaces use: for each folder that holds a session's
//      checkout or a workspace's folder that is a git clone (E:\repos for E:\repos\Deskbar), that folder\<repository name>,
//      when it exists and its origin is the repository. A tracker issue that links no known repository, the way
//      BackendAPITasks#4 would without its link to EuroCredit.CRM2Alta.API, finds E:\repos\BackendAPITasks this way.
//   4. Failing all, the folder that holds the newest such clone (the user's repos folder, typically), with
//      NoClone set, so the session still starts, reads the thread, and clones the repository there or asks. Only a clone's
//      parent counts, never a drive's root: a session run in E:\repos by this very step is not a clone, so it does not
//      move the next thread up to E:\.
//   Steps 3 and 4 take a folder only when Claude Code already trusts it (`trusted`, ClaudeTrust.TrustedBy over its
//   .claude.json): Deskbar never trusts a folder it guessed, and a background start in an untrusted one fails with nobody
//   to answer the prompt (review of this change). An untrusted folder is passed over.
//   5. When none of that finds a folder: the workspace found below, if any, and no folder, so the task is the person's,
//      with nothing started, as before.
// THE WORKSPACE IS ASKED SEPARATELY, the first answer winning: a then b for each repository in the list's order, and only
// when no repository answers those, c for each:
//   a. the workspace whose own Folder is a clone of it (step 1);
//   b. the workspace of the newest session in a clone of it whose task is FILED in one. Not simply the newest session's
//      (Deskbar task 5ae73526, 2026-12-15, "why doesn't this have a workspace?"): stock#716 was assigned eight minutes
//      after a one-off task with no workspace had a session in the stock clone, and copied its "no workspace" while every
//      other stock task sat in GPH. One unfiled task must not unfile every thread after it.
//   c. the workspace most filed tasks with a pull request or a taken thread in it sit in, the latest changed on a tie.
//      Why (Deskbar task 86525640, 2026-12-22, "why no workspace?"): intra-old had no clone Claude Code trusted, so each
//      of its threads started in a guessed folder (step 4), which says nothing about a workspace, and six of them in a row
//      landed in none. The board knew better: a task filed in intra had a pull request in intra-old. This also makes one
//      filing by hand count: file one thread's task, and the repository's next threads follow it, clone or no clone.
//      c comes after a and b of every repository, a linked one's too: a tracker repository (BackendAPITasks) has threads
//      about many projects, so where its last threads were filed says less than the known home of the code this one links.
//   None of these: no workspace. Making one (a real virtual desktop) for a thread is not this code's call.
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
    /// <param name="trusted">Whether Claude Code trusts a folder (ClaudeTrust.TrustedBy), asked of steps 3 and 4 only.</param>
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
        Func<string, Maybe<string>> originOf, Func<string, bool> exists, Func<string, bool> trusted)
    {
        // One read of each folder's origin, and one look at whether it exists, per call, however many repositories and
        // steps ask about it: both can touch the disk, and this runs on the UI thread.
        var origins = new Dictionary<string, Maybe<string>>(StringComparer.OrdinalIgnoreCase);
        var there = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Exists(string folder) => there.TryGetValue(folder, out var known) ? known : there[folder] = exists(folder);
        Maybe<string> Origin(string folder) =>
            origins.TryGetValue(folder, out var known) ? known : origins[folder] = Exists(folder) ? originOf(folder) : Maybe<string>.None;
        bool CloneOf(string folder, string repo) => Origin(folder).Map(r => Same(r, repo)).GetValueOrDefault(false);

        var checkouts = Checkouts(board);
        var known = repos
            .Select(repo => FromWorkspaces(repo, homes, Exists).Or(() => FromSessions(repo, checkouts, CloneOf)))
            .FirstOrDefault(found => found.HasValue);
        var filed = Checkouts(board, filedOnly: true);
        var workspace = repos.Select(repo => FromWorkIn(repo, homes, filed, CloneOf))
            .Concat(repos.Select(repo => FromThreads(repo, board)))
            .FirstOrDefault(found => found.HasValue);
        // A folder found here is final. A workspace whose folder is gone leaves the folder to the steps below; nothing found
        // there either leaves it the person's task in that workspace.
        if (known.HasValue && known.Value.Folder.HasValue) return known.Value with { Workspace = workspace };
        var parents = Parents(homes, checkouts, Origin);
        return Beside(repos, parents, CloneOf, trusted)
            .Or(() => InReposFolder(repos, parents, trusted))
            .Map(found => found with { Workspace = workspace })
            .GetValueOrDefault(new InboxPlace(workspace, Maybe<string>.None));
    }

    // Step 1: the first workspace whose own folder is a clone of the repository.
    static Maybe<InboxPlace> FromWorkspaces(string repo, IReadOnlyList<WorkspaceHome> homes, Func<string, bool> exists) =>
        homes.FirstOrDefault(home => home.FolderRepo.Map(r => Same(r, repo)).GetValueOrDefault(false)) is { } home
            ? new InboxPlace(home.Id, home.FolderRoot.Where(exists))
            : Maybe<InboxPlace>.None;

    // a and b of "THE WORKSPACE IS ASKED SEPARATELY" above: the workspace whose Folder is the repository, or the one the
    // newest filed session in a clone of it sits in.
    static Maybe<Guid> FromWorkIn(string repo, IReadOnlyList<WorkspaceHome> homes, IReadOnlyList<(TaskItem Task, string Root)> filed,
        Func<string, string, bool> cloneOf) =>
        FromWorkspaces(repo, homes, _ => false).Bind(home => home.Workspace)
            .Or(() => filed.FirstOrDefault(s => cloneOf(s.Root, repo)) is { Task: not null } worked ? worked.Task.WorkspaceId : Maybe<Guid>.None);

    // c: the filed tasks' own GitHub threads vote, one vote a task however many threads it has there. A count, not simply
    // the newest task, because one task's stray pull request in another project's repository is common (an intra task fixed
    // something in Deskbar) and must not outvote the tasks that belong there. An issue the task filed for a colleague, or a
    // question it asked on their pull request, is the colleague's work in their repository, so it does not vote.
    static Maybe<Guid> FromThreads(string repo, TaskBoard board) =>
        board.Tasks
            .Where(task => task.WorkspaceId.HasValue
                && (task.PullRequests.Any(pull => Same($"{pull.Owner}/{pull.Repo}", repo))
                    || task.Issues.Any(issue => issue.Side is not (IssueSide.Filed or IssueSide.Asked)
                        && Same($"{issue.Link.Owner}/{issue.Link.Repo}", repo))))
            .GroupBy(task => task.WorkspaceId.Value)
            .OrderByDescending(tasks => tasks.Count())
            .ThenByDescending(tasks => tasks.Max(task => task.UpdatedAt))
            .Select(tasks => Maybe.From(tasks.Key))
            .FirstOrDefault();

    // Every session of every task, newest first, by its checkout; a checkout counts once, at its newest session, so a busy
    // clone's git config is read once however many sessions ran there. `filedOnly` keeps only the sessions of tasks filed
    // in a workspace; its folders are among the full list's, so Place's memo still reads each one once.
    static IReadOnlyList<(TaskItem Task, string Root)> Checkouts(TaskBoard board, bool filedOnly = false) =>
        board.Tasks
            .Where(task => !filedOnly || task.WorkspaceId.HasValue)
            .SelectMany(task => task.Sessions.Select(session => (Task: task, Session: session)))
            .Where(s => !string.IsNullOrWhiteSpace(s.Session.Folder))
            .OrderByDescending(s => s.Session.Joined)
            .Select(s => (s.Task, Root: MisfiledTasks.FolderKey(s.Session.Folder)))
            .DistinctBy(s => s.Root, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    // Step 2: the newest session's checkout that is a clone of the repository.
    static Maybe<InboxPlace> FromSessions(string repo, IReadOnlyList<(TaskItem Task, string Root)> checkouts, Func<string, string, bool> cloneOf) =>
        checkouts.FirstOrDefault(s => cloneOf(s.Root, repo)) is { Task: not null } found
            ? new InboxPlace(Maybe<Guid>.None, found.Root)
            : Maybe<InboxPlace>.None;

    // The folders that hold a git clone a session ran in or a workspace uses, the newest session's first, each once. A
    // folder with no GitHub origin (a session run in E:\repos itself, the home folder) is not a clone and gives no parent,
    // and neither does a drive's root, so the answer never climbs to E:\ or C:\Users.
    static IReadOnlyList<string> Parents(IReadOnlyList<WorkspaceHome> homes, IReadOnlyList<(TaskItem Task, string Root)> checkouts,
        Func<string, Maybe<string>> origin) =>
        checkouts.Select(s => s.Root)
            .Concat(homes.SelectMany(home => home.FolderRoot.ToList()))
            .Where(folder => origin(folder).HasValue)
            .Select(folder => Path.GetDirectoryName(folder.TrimEnd('\\', '/')))
            .OfType<string>()
            .Where(parent => parent.Length > 0 && !ClaudeTrust.IsDriveRoot(parent))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    // Step 3: a clone of one of the repositories (in the list's order) under the name GitHub gives it, beside a known clone.
    static Maybe<InboxPlace> Beside(IReadOnlyList<string> repos, IReadOnlyList<string> parents, Func<string, string, bool> cloneOf,
        Func<string, bool> trusted) =>
        repos.Where(repo => NameOf(repo).Length > 0)
            .SelectMany(repo => parents.Select(parent => (Repo: repo, Folder: Path.Combine(parent, NameOf(repo)))))
            .FirstOrDefault(c => cloneOf(c.Folder, c.Repo) && trusted(c.Folder)) is { Folder: not null } found
            ? new InboxPlace(Maybe<Guid>.None, found.Folder)
            : Maybe<InboxPlace>.None;

    // Step 4: the folder that holds the newest clone, where the session can clone what it needs. NoClone names the first
    // repository, the one the thread is placed by. The parents came from clones that exist, so a parent exists too.
    static Maybe<InboxPlace> InReposFolder(IReadOnlyList<string> repos, IReadOnlyList<string> parents, Func<string, bool> trusted) =>
        parents.FirstOrDefault(trusted) is { } folder
            ? new InboxPlace(Maybe<Guid>.None, folder, repos.FirstOrDefault())
            : Maybe<InboxPlace>.None;

    // "owner/repo" to "repo", the folder name `gh repo clone` and `git clone` give it.
    static string NameOf(string repo) => repo.Trim().Split('/') is [_, var name] ? name : "";

    static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
