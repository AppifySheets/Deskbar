using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// A HOSTED SESSION'S WORKTREE, MADE AGAIN FOR A COMMENT (Deskbar task 16693cca, 2026-12-22).
//
// WHY. A task that waits on its user for days has no process on the server, and the server's worktree sweep
// (WorktreeCleanup) removes its worktree: the sweep judges by the server's own board, which has no hosted tasks, so once
// nothing was written there for half a day and everything in it is on main, nobody seems to own it. The conversation is
// kept, but `claude --resume` runs in that folder and reads the conversation by its path, so every comment was refused with
// "the folder ... no longer exists" and the task could not be woken. The sweep is right to free the disk, since it only
// takes a worktree that holds no work of its own. So the folder is made again, at the same path, when a comment needs it.
//
// WHERE IT STANDS. Detached, as the server's other task worktrees do: at origin's copy of the branch the folder is named
// for (HostedClones.WorktreeFolder, "remote-<branch>", or FreshFolder, the same with the task's short id) when origin has it, else at origin's default branch. No branch is
// moved or made here, so a local branch with commits of its own is never touched; the session is told what happened
// (SessionBriefing.WorktreeMadeAgain) and checks out the branch it wants.
//
// Only a folder of the shape <clone>\.claude\worktrees\<name> whose clone is still there is made: anything else that is
// gone (a clone deleted by hand) is not Deskbar's to invent. The caller holds the repo's lock.
public static partial class RemovedWorktree
{
    /// <summary>The clone a worktree folder belongs to, by its path alone (it need not exist); none for any other folder.</summary>
    public static Maybe<string> CloneOf(string folder) =>
        folder.Length > 0
        && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder)) is { } worktrees
        && string.Equals(Path.GetFileName(worktrees), "worktrees", StringComparison.OrdinalIgnoreCase)
        && Path.GetDirectoryName(worktrees) is { } claude
        && string.Equals(Path.GetFileName(claude), ".claude", StringComparison.OrdinalIgnoreCase)
        && Path.GetDirectoryName(claude) is { } clone
            ? clone
            : Maybe<string>.None;

    /// <summary>
    /// Makes the worktree <paramref name="folder"/> of <paramref name="clone"/> again and answers what it stands at
    /// ("origin/main"). A failure carries git's own words.
    /// </summary>
    public static async Task<Result<string>> MakeAgain(IGit git, string clone, string folder, TimeSpan timeout)
    {
        // Brought up to date first, but a fetch that fails (no network, another fetch in the same clone) does not keep the
        // session asleep: what the clone already knows of origin is a good enough place to wake in.
        await git.Run(clone, timeout, "fetch", "--prune", "origin").ConfigureAwait(false);
        // A folder deleted by hand is still registered until pruned, and `worktree add` refuses its path.
        await git.Run(clone, "worktree", "prune").ConfigureAwait(false);

        var branch = await NamedBranch(git, clone, Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))).ConfigureAwait(false);
        if (branch.HasNoValue) branch = await SessionHosting.DefaultBranchOf(git, clone).ConfigureAwait(false);
        if (branch.HasNoValue) return Result.Failure<string>($"its worktree {folder} was removed, and origin's default branch could not be read to make it again");

        var added = await git.Run(clone, timeout, "worktree", "add", "--detach", folder, $"refs/remotes/origin/{branch.Value}").ConfigureAwait(false);
        return added.IsSuccess
            ? $"origin/{branch.Value}"
            : Result.Failure<string>($"its worktree {folder} was removed and could not be made again: {added.Error.Trim()}");
    }

    // The branch a "remote-<branch>" folder was made for, while origin still has it. A task's own folder carries the task's
    // short id as well ("remote-main-a9475f99"), so when the whole name is no branch it is read again without the id: such
    // a folder may stand on any branch, not only the default one (RemoteHosting.Prepare, Deskbar task 09fe9147).
    static async Task<Maybe<string>> NamedBranch(IGit git, string clone, string name)
    {
        if (!name.StartsWith(HostedClones.FolderPrefix, StringComparison.Ordinal)) return Maybe<string>.None;
        var whole = name[HostedClones.FolderPrefix.Length..].Replace('+', '/');
        var named = await OnOrigin(git, clone, whole).ConfigureAwait(false);
        return named.HasValue || !TaskSuffix().IsMatch(whole)
            ? named
            : await OnOrigin(git, clone, TaskSuffix().Replace(whole, "")).ConfigureAwait(false);
    }

    [GeneratedRegex("-[0-9a-f]{8}$")]
    private static partial Regex TaskSuffix();

    static async Task<Maybe<string>> OnOrigin(IGit git, string clone, string name) =>
        HostedClones.SafeBranch(name) is { IsSuccess: true } branch
        && (await git.Run(clone, "rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{branch.Value}").ConfigureAwait(false)).IsSuccess
            ? branch.Value
            : Maybe<string>.None;
}
