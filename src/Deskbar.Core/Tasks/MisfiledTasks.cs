using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A TASK FILED IN THE WRONG WORKSPACE (Deskbar task bfa53bb3). A task takes its workspace from where it was made: the
// VS Code window of the session that filed it, its session's own task, or the latest task in the session's repository
// (RemoteControl.ClaudeHook SessionWorkspace). That goes wrong when the work turns out to be somebody else's. On
// 2026-12-03 "start this and fix it" on a Gepha note was filed in the Deskbar workspace, because the session started in
// the Deskbar checkout; every pull request it opened was in gepha-geo repositories, and the user noticed only at the end.
//
// This decides, from the board alone, which tasks look filed in the wrong workspace and where they belong. The sweep
// (TaskService.MoveMisfiled) MOVES each such task there and writes one line into its chat saying from where and why, with
// "Move back to …" and "Keep it here" under it; once per task (TaskItem.MoveOffered), so a task moved back stays put.
//
// IT USED TO ASK FIRST (Deskbar task 19b09bce). The first build only offered the move, with "Move to …" under the line, and
// the task stayed where it was until somebody clicked. On 2026-12-12 the user found the pull-request nudge task, all of
// whose pull requests are in AppifySheets/Deskbar, still in GPH a day after its offer: "it should have been automatically
// moved". The evidence needed for a move is unchanged and strict (below), so the move is made and the user can undo it. An
// offer an older build wrote and nobody answered is weighed again like a task never looked at, and a move it leads to
// settles that offer (OpenOffer). Moving a task by hand settles every open move line on it (TaskBoard.MoveTo), so a task
// the user placed himself is never taken back by an offer he did not click.
//
// THE SIGNALS, AS THE USER PICKED THEM (the task's design question, 2026-12-07):
//   * PULL REQUESTS DECIDE when the task has any. Each repository has a home: the workspace whose Folder is a checkout of
//     it (the "Folder fix": WorkspaceHome.FolderRepo), or else the workspace most of its OTHER tasks' pull requests sit
//     in. The vote needs at least MinVotes tasks and two thirds of them in one group, so a repository worked on from
//     everywhere has no home and asks nothing. Every pull request's repository must have a home, and the homes must
//     share one group: then that group is where the task belongs. When pull requests exist, nothing else is read: the
//     session's folder is exactly what filed the Cartu task wrongly, so it may not outvote them.
//   * WITHOUT PULL REQUESTS, the related tasks and the session's folder must AGREE. A related link alone is too weak:
//     a Deskbar fix for a bug seen in another workspace's task is related to it and still Deskbar's (this very task is
//     related to the Cartu task, now in core-api). So every related task must sit in one group, and every session folder's
//     repository must have its home in that same group (a workspace's Folder, or the vote of other tasks' sessions).
//     Either signal missing means no offer. This is stricter than the question put it ("a related task decides; without
//     that, the folder"); the related-alone case misfired on this task itself, so it was tightened.
//   * GROUPS ARE COMPARED, NOT WORKSPACES. The user's own core-apis pull requests are split between GPH and core-api, two
//     workspaces of one group, so a move inside a group is the user's taste and never offered. The offer names the
//     workspace, though: the one most of the evidence points at within that group.
//
// WHAT IS LEFT ALONE: closed tasks (the move is about work still on the board), tasks with no workspace, subtasks (they
// live where their parent does, and move with it), and any task already moved or offered once.
public static class MisfiledTasks
{
    /// <summary>The fewest other tasks that must have worked in a repository before their workspaces make its home.</summary>
    public const int MinVotes = 2;

    /// <summary>
    /// Every move to make now: one per open, never-moved task whose work belongs in another group of workspaces, and one
    /// per open offer an older build wrote and nobody answered. <paramref name="workspaces"/> is every workspace that
    /// exists, with its group and what its Folder says.
    /// </summary>
    public static IReadOnlyList<MisfiledMove> Moves(TaskBoard board, IReadOnlyList<WorkspaceHome> workspaces)
    {
        var byId = workspaces.GroupBy(w => w.Id).ToDictionary(g => g.Key, g => g.First());
        // A workspace in no group is a group of its own: its id stands for the group.
        Guid GroupOf(Guid workspace) => byId[workspace].GroupId.GetValueOrDefault(workspace);
        // The tasks that can vote: those in a workspace that still exists.
        var placed = board.Tasks.Where(t => t.WorkspaceId.HasValue && byId.ContainsKey(t.WorkspaceId.Value)).ToArray();
        var pullVotes = placed
            .SelectMany(t => t.PullRequests.Select(RepoOf).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(repo => (Key: repo, Vote: new Vote(t.Id, t.WorkspaceId.Value))))
            .ToLookup(v => v.Key, v => v.Vote, StringComparer.OrdinalIgnoreCase);
        var folderVotes = placed
            .SelectMany(t => FoldersOf(t).Select(folder => (Key: folder, Vote: new Vote(t.Id, t.WorkspaceId.Value))))
            .ToLookup(v => v.Key, v => v.Vote, StringComparer.OrdinalIgnoreCase);
        var context = new Context(board, byId, GroupOf, pullVotes, folderVotes);
        // An adopted task is a placeholder for a session that may yet join its real task; a comment on it would keep it
        // from being cleaned up then (TaskBoard.OnlyAdoptedFor needs it commentless), so it is left alone.
        return placed
            .Where(t => t.IsOpen && t.ParentId.HasNoValue && !t.Adopted && (!t.MoveOffered || OpenOffer(t).HasValue))
            .Select(t => MoveFor(t, context).Map(move => move with { Offer = OpenOffer(t) }))
            .Where(move => move.HasValue)
            .Select(move => move.Value)
            .ToArray();
    }

    // A FOLDER THAT BELONGS TO ANOTHER WORKSPACE IS NOT GUESSED (Deskbar task 1afff19c; Petre: "when a task is filed in a
    // wrong workspace and is moved to the correct one, folder for the correct workspace shouldn't be added to the wrong
    // one as the starting folder and i shouldn't be asked to choose", asked "when i add a new task, after i select
    // workspace"). A workspace with no Folder of its own guesses where a new task starts from the sessions of every task
    // filed on it (ClaudeStart.NewTaskFolders). A misfiled task leaves traces behind when it moves: its subtasks a hand
    // move did not take, a closed one the sweep never moves, a task closed before the sweep looked. Their sessions ran in
    // the other workspace's repository, so the wrong workspace went on offering that repository, and with two folders
    // the add box asked which one on every start.
    //
    // So a folder whose home is in another GROUP is left out of a workspace's guesses. The home is decided as the sweep
    // decides it (Home, with no task excluded): a workspace whose Folder is that repository, else the vote of every task
    // that has worked there, MinVotes at least and two thirds in one group. A folder used from everywhere has no home and
    // stays a guess wherever it was used; a folder shared inside one group stays too, as the sweep never moves inside one.
    // Only guesses go: a workspace's own Folder is the user's choice and always offered, a subtask's parent repo too
    // (ClaudeStart.NewTaskFolders), and a task that already has a session starts at its own repository whatever this
    // says. A folder a task on this workspace works in after the user answered a move here ("Keep it here", "Move back",
    // TaskItem.MoveOffered while it still sits here) is his choice too, so it stays a guess (review).
    /// <summary>
    /// The folders, as <see cref="FolderKey"/> spells them, that tasks have worked in and whose home is in another group
    /// than <paramref name="workspace"/>'s (see above): ClaudeStart leaves them out of that workspace's guessed folders.
    /// Empty for a workspace that is not among <paramref name="workspaces"/>.
    /// </summary>
    public static IReadOnlyCollection<string> ForeignFolders(TaskBoard board, IReadOnlyList<WorkspaceHome> workspaces, Guid workspace)
    {
        var byId = workspaces.GroupBy(w => w.Id).ToDictionary(g => g.Key, g => g.First());
        if (!byId.ContainsKey(workspace)) return [];
        Guid GroupOf(Guid id) => byId[id].GroupId.GetValueOrDefault(id);
        var here = GroupOf(workspace);
        var kept = board.Tasks.Where(t => t.MoveOffered && t.WorkspaceId.HasValue && t.WorkspaceId.Value == workspace)
            .SelectMany(FoldersOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var votes = board.Tasks.Where(t => t.WorkspaceId.HasValue && byId.ContainsKey(t.WorkspaceId.Value))
            .SelectMany(t => FoldersOf(t).Select(folder => (Key: folder, Vote: new Vote(t.Id, t.WorkspaceId.Value))))
            .ToLookup(v => v.Key, v => v.Vote, StringComparer.OrdinalIgnoreCase);
        return votes
            .Where(folder => !kept.Contains(folder.Key))
            .Where(folder => Home(new HashSet<Guid>(), folder,
                    byId.Values.Where(w => w.FolderRoot.Map(r => r.Equals(folder.Key, StringComparison.OrdinalIgnoreCase)).GetValueOrDefault(false)),
                    GroupOf)
                .Map(home => GroupOf(home) != here).GetValueOrDefault(false))
            .Select(folder => folder.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // AN OFFER NOBODY ANSWERED (Deskbar task 19b09bce): a build before this one only offered the move, as a Deskbar line
    // naming the target (TaskComment.OffersMove) with "Move to …" under it. While that line is unsettled, the task is
    // weighed again with today's evidence, like one never looked at, and a move settles the offer. The offer's own target
    // is not trusted as it stands: the line never recorded where the task was when it was written, so it cannot tell a
    // task still misfiled from one the user has placed since (review finding 1 of 19b09bce). A hand move under this build
    // settles the line (TaskBoard.MoveTo); one made under the older build is caught by the evidence alone.
    static Maybe<Guid> OpenOffer(TaskItem task) =>
        task.Comments.TryFirst(c => c is { OffersMove.HasValue: true, MovedHere: false, Settled.HasValue: false }).Map(c => c.Id);

    /// <summary>A repository as the vote and the Folder fix spell it: "owner/repo", lower case.</summary>
    public static string RepoOf(PullRequestLink link) => $"{link.Owner}/{link.Repo}".ToLowerInvariant();

    /// <summary>A folder's repository as a path, spelled one way: a worktree counts as its repository, no end slash.</summary>
    public static string FolderKey(string folder) => ClaudeStart.RepoOf(folder).TrimEnd('\\', '/');

    // One task's say on where a repository's work lives.
    sealed record Vote(Guid Task, Guid Workspace);

    sealed record Context(
        TaskBoard Board,
        IReadOnlyDictionary<Guid, WorkspaceHome> Workspaces,
        Func<Guid, Guid> GroupOf,
        ILookup<string, Vote> PullVotes,
        ILookup<string, Vote> FolderVotes);

    static IEnumerable<string> FoldersOf(TaskItem task) =>
        task.Sessions.Where(s => s.Folder.Trim().Length > 0).Select(s => FolderKey(s.Folder)).Distinct(StringComparer.OrdinalIgnoreCase);

    static Maybe<MisfiledMove> MoveFor(TaskItem task, Context context)
    {
        var here = context.GroupOf(task.WorkspaceId.Value);
        var repos = task.PullRequests.Select(RepoOf).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        // The task's own subtasks do not vote on where it belongs: they sit in its workspace only because they were made
        // under it, so they would outvote its move with its own misfiling (review finding 2).
        var own = context.Board.Tasks.Where(t => t.ParentId.HasValue && t.ParentId.Value == task.Id).Select(t => t.Id)
            .Append(task.Id).ToHashSet();
        return repos.Length > 0 ? ByPullRequests(task, repos, here, own, context) : ByRelatedAndFolder(task, here, own, context);
    }

    // Pull requests decide (see the top of the file). The move goes to the workspace most of the repositories call home.
    static Maybe<MisfiledMove> ByPullRequests(TaskItem task, IReadOnlyList<string> repos, Guid here, IReadOnlySet<Guid> own, Context context)
    {
        var homes = repos
            .Select(repo => Home(own, context.PullVotes[repo],
                context.Workspaces.Values.Where(w => w.FolderRepo.Map(r => r.Equals(repo, StringComparison.OrdinalIgnoreCase)).GetValueOrDefault(false)),
                context.GroupOf))
            .ToArray();
        if (homes.Any(h => h.HasNoValue)) return Maybe<MisfiledMove>.None;
        var groups = homes.Select(h => context.GroupOf(h.Value)).Distinct().ToArray();
        if (groups.Length != 1 || groups[0] == here) return Maybe<MisfiledMove>.None;
        var target = MostNamed(homes.Select(h => h.Value));
        var name = context.Workspaces[target].Name;
        var listed = Listed(repos.Select(repo => $"[{repo}](https://github.com/{repo})").ToArray());
        var from = context.Workspaces[task.WorkspaceId.Value].Name;
        var markdown = repos.Count == 1
            ? $"Moved here from **{from}**: its pull requests are in {listed}, and that repository's work is filed in **{name}**."
            : $"Moved here from **{from}**: its pull requests are in {listed}, and those repositories' work is filed in **{name}**.";
        return new MisfiledMove(task.Id, task.WorkspaceId.Value, target, markdown, Maybe<Guid>.None);
    }

    // No pull requests: the related tasks and the session's folders must agree on one group (see the top of the file).
    static Maybe<MisfiledMove> ByRelatedAndFolder(TaskItem task, Guid here, IReadOnlySet<Guid> own, Context context)
    {
        // The cheap tests first: this runs for every open task without pull requests on every sweep, and the board's
        // RelatedOf sorts the whole board (TaskBoard.Listed), so the links are read straight off the tasks instead.
        var folders = FoldersOf(task).ToArray();
        if (folders.Length == 0) return Maybe<MisfiledMove>.None;
        var related = context.Board.Tasks
            .Where(t => t.Id != task.Id && (task.Related.Contains(t.Id) || t.Related.Contains(task.Id)))
            .Where(r => r.WorkspaceId.HasValue && context.Workspaces.ContainsKey(r.WorkspaceId.Value))
            .ToArray();
        if (related.Length == 0) return Maybe<MisfiledMove>.None;
        var relatedGroups = related.Select(r => context.GroupOf(r.WorkspaceId.Value)).Distinct().ToArray();
        if (relatedGroups.Length != 1 || relatedGroups[0] == here) return Maybe<MisfiledMove>.None;
        var homes = folders
            .Select(folder => Home(own, context.FolderVotes[folder],
                context.Workspaces.Values.Where(w => w.FolderRoot.Map(r => r.Equals(folder, StringComparison.OrdinalIgnoreCase)).GetValueOrDefault(false)),
                context.GroupOf))
            .ToArray();
        if (homes.Any(h => h.HasNoValue) || homes.Any(h => context.GroupOf(h.Value) != relatedGroups[0])) return Maybe<MisfiledMove>.None;
        // The folder's home is the more specific of the two: a related note can sit at the group's head workspace while
        // the work is filed in one of its members.
        var target = MostNamed(homes.Select(h => h.Value));
        var name = context.Workspaces[target].Name;
        var titles = Listed(related.Select(r => $"\"{FirstLine(r.Title)}\"").ToArray());
        var from = context.Workspaces[task.WorkspaceId.Value].Name;
        var markdown = $"Moved here from **{from}**: it is related to {titles}, and its session works in "
                       + $"{Listed(folders.Select(f => $"`{f}`").ToArray())}, whose work is filed in **{name}**.";
        return new MisfiledMove(task.Id, task.WorkspaceId.Value, target, markdown, Maybe<Guid>.None);
    }

    // Where a repository's work lives, or none when that is not clear. A workspace whose Folder is that repository wins
    // (the user set it); two such workspaces in different groups say nothing. Otherwise the other tasks vote, one vote each,
    // and the home needs MinVotes of them with two thirds in one group; within that group the workspace with the most votes
    // is the home (the first one counted on a tie).
    static Maybe<Guid> Home(IReadOnlySet<Guid> own, IEnumerable<Vote> votes, IEnumerable<WorkspaceHome> named, Func<Guid, Guid> groupOf)
    {
        var chosen = named.Select(w => w.Id).ToArray();
        if (chosen.Length > 0)
            return chosen.Select(groupOf).Distinct().Count() == 1 ? chosen[0] : Maybe<Guid>.None;
        var counted = votes.Where(v => !own.Contains(v.Task)).Select(v => v.Workspace).ToArray();
        if (counted.Length < MinVotes) return Maybe<Guid>.None;
        var biggest = counted.GroupBy(groupOf).OrderByDescending(g => g.Count()).First();
        return biggest.Count() * 3 >= counted.Length * 2 ? MostNamed(biggest) : Maybe<Guid>.None;
    }

    // The workspace named most often, the first one named on a tie.
    static Guid MostNamed(IEnumerable<Guid> named) => named.GroupBy(w => w).OrderByDescending(g => g.Count()).First().Key;

    // "a", "a and b", "a, b and c".
    static string Listed(IReadOnlyList<string> parts) =>
        parts.Count <= 1 ? string.Concat(parts) : $"{string.Join(", ", parts.Take(parts.Count - 1))} and {parts[^1]}";

    static string FirstLine(string text) => text.Split('\n')[0].Trim();
}

/// <summary>
/// What the misfiled-task check knows of a workspace (Deskbar task bfa53bb3): its id, name and group, and what its Folder
/// says: <see cref="FolderRepo"/> the "owner/repo" of the folder's git origin (GitOrigin.RepoOf), and
/// <see cref="FolderRoot"/> the folder as MisfiledTasks.FolderKey spells it. Both none for a workspace with no Folder.
/// </summary>
public sealed record WorkspaceHome(Guid Id, string Name, Maybe<Guid> GroupId, Maybe<string> FolderRepo, Maybe<string> FolderRoot);

/// <summary>
/// A move of a task from workspace <paramref name="From"/> to <paramref name="To"/> (Deskbar task 19b09bce), with the chat
/// line that says why. <paramref name="Offer"/> is an older build's unanswered offer this move carries out, which it settles.
/// </summary>
public sealed record MisfiledMove(Guid TaskId, Guid From, Guid To, string Markdown, Maybe<Guid> Offer);
