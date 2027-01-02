using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// Where the server keeps its clone of a repo a client asked it to run a session in (design, "Folders on the server";
// plan docs/superpowers/plans/2026-12-10-remote-sessions-step3.md, PR B). Pure: the App lists the clones it finds under
// its root and says whether a path is taken; this decides.
//
// Only GitHub repos for now: a repo is named by "owner/repo", read with the same GitOrigin parser the rest of Deskbar
// uses for pull requests, so both PCs and every feature agree on what a repo is.
//
// Everything in a HostedFolder comes from the other PC, so it is checked here before any of it becomes a path or a git
// argument: a relative path that climbs out of the root or names a drive, or a branch git would read as an option, is
// refused rather than cleaned up.
public static class HostedClones
{
    // A clone found under the server's root: its folder, and its repo as GitOrigin.OfFolder reads it ("owner/repo").
    public sealed record Clone(string Folder, string Repo);

    // What to do for a start: the clone folder to use, whether it has to be cloned first, the URL to clone from, and for
    // a branch the branch and the worktree folder to start in.
    public sealed record Plan(string CloneFolder, bool CloneFirst, string CloneUrl, Maybe<(string Branch, string Folder)> Worktree)
    {
        // The worktree stands detached at origin's copy of the branch, in a folder of the task's own (ForFreshStart), never
        // on the branch itself. False for every plan Resolve makes.
        public bool Detached { get; init; }
    }

    // The rule, in order: the same relative path under the root when the clone there is this repo; else any clone under
    // the root of this repo; else clone into the relative path when nothing is there; else, and for a folder outside the
    // client's root, <root>\<owner>\<repo>. `paths` is the SERVER's rule for comparing its own folders (HostPaths): ignoring
    // case on Windows, ordinal on Linux, where two clones whose paths differ only in case are two clones.
    public static Result<Plan> Resolve(string root, HostedFolder folder, IReadOnlyCollection<Clone> clones, Func<string, bool> taken, HostPaths paths)
    {
        var repo = GitOrigin.RepoOfUrl(folder.Origin);
        if (repo.HasNoValue) return Result.Failure<Plan>($"Only GitHub repos can run on the server for now, and {folder.Origin} is not one.");
        // The parser allows dots in owner and repo, so ".." would get through it and climb out of the root in byOwner.
        if (SafeRelative(repo.Value).IsFailure) return Result.Failure<Plan>($"The repo name {repo.Value} is not one the server will use.");
        var branch = folder.Branch is null ? Result.Success(Maybe<string>.None) : SafeBranch(folder.Branch).Map(Maybe.From);
        if (branch.IsFailure) return Result.Failure<Plan>(branch.Error);
        var relative = folder.Relative is null ? Result.Success(Maybe<string>.None) : SafeRelative(folder.Relative).Map(Maybe.From);
        if (relative.IsFailure) return Result.Failure<Plan>(relative.Error);

        var ownerAndName = repo.Value.Split('/');
        // A repo NAME is GitHub's, which ignores case on every OS; only the folders follow the server's rule.
        var sameRepo = clones.Where(c => string.Equals(c.Repo, repo.Value, StringComparison.OrdinalIgnoreCase)).ToList();
        var atRelative = relative.Value.Map(r => Path.GetFullPath(Path.Combine(root, r)));
        var byOwner = Path.GetFullPath(Path.Combine(root, ownerAndName[0], ownerAndName[1]));

        Result<(string Folder, bool CloneFirst)> chosen =
            atRelative.TryGetValue(out var here) && sameRepo.FirstOrDefault(c => paths.SameFull(c.Folder, here)) is { } exact ? (exact.Folder, false)
            : sameRepo.OrderBy(c => c.Folder, paths.Comparer).FirstOrDefault() is { } any ? (any.Folder, false)
            : atRelative.TryGetValue(out var fresh) && !taken(fresh) ? (fresh, true)
            : !taken(byOwner) ? (byOwner, true)
            : Result.Failure<(string, bool)>($"{byOwner} is taken by something that is not a clone of {repo.Value}.");

        // Cloned from GitHub over HTTPS whatever form the client's origin has: the server's own git credentials decide
        // access, and an SSH address would need a key the server may not have.
        return chosen.Map(c => new Plan(c.Folder, c.CloneFirst, $"https://github.com/{repo.Value}.git",
            branch.Value.Map(b => (b, WorktreeFolder(c.Folder, b)))));
    }

    // A FRESH START FROM THE CLIENT'S MAIN CHECKOUT (HostedFolder.Fresh, task 12bb31f2): the plan's worktree moves to a
    // folder of the task's own and stands detached at origin's copy of the default branch, as the shared worktree already
    // did when the clone's main checkout had that branch. The session makes its own branch to push, as task sessions do.
    // Its own folder so several such starts of one repo run at once: the shared remote-<branch> folder takes one session at
    // a time (RemoteHosting.Reuse refuses a folder another session uses). A plan with no worktree stays as it is.
    public static Plan ForFreshStart(Plan plan, Guid taskId) =>
        plan.Worktree.TryGetValue(out var worktree)
            ? plan with { Worktree = Maybe.From((worktree.Branch, FreshFolder(plan.CloneFolder, worktree.Branch, taskId))), Detached = true }
            : plan;

    // A RE-START OF THE TASK IN ITS FRESH FOLDER (review of PR 1209, finding 2). The folder is the task's own, so whatever
    // its session left there is this task's: it is never refused for being on another branch (the session made its own) or
    // for holding work. With nothing origin lacks (SessionMove.NotPushed passes) it is brought up to origin's copy of the
    // default branch, detached; with uncommitted changes or commits origin lacks, it is used as it stands, untouched, and
    // Why says what it holds.
    public sealed record FreshReuse(bool BringUp, string Why);

    public static FreshReuse FreshReuseOf(string folder, SessionMove.WorkFacts facts) =>
        SessionMove.NotPushed(folder, facts).Match(
            why => new FreshReuse(false, why),
            () => new FreshReuse(true, ""));

    // The fresh start's folder: the shared worktree's name and the task id's first eight characters, as Deskbar shows ids.
    public static string FreshFolder(string clone, string branch, Guid taskId) =>
        WorktreeFolder(clone, branch) + OwnSuffix(taskId);

    // Whether a folder is the task's own (FreshFolder), by its name.
    public static bool IsFreshFolder(string folder, Guid taskId) =>
        Path.GetFileName(folder) is var name && name.StartsWith(FolderPrefix, StringComparison.Ordinal) && name.EndsWith(OwnSuffix(taskId), StringComparison.Ordinal);

    static string OwnSuffix(Guid taskId) => "-" + taskId.ToString("N")[..8];

    // What every worktree folder the server makes starts with.
    public const string FolderPrefix = "remote-";

    // Where a branch's worktree goes inside a clone: beside the worktrees Claude sessions make themselves, under a name
    // that says it is the server's (remote-...) and is a valid folder name for any branch name SafeBranch lets through.
    public static string WorktreeFolder(string clone, string branch) =>
        Path.Combine(clone, ".claude", "worktrees", FolderPrefix + branch.Replace('/', '+'));

    // A path under the root: relative, no drive, no "..", no "." segment, no character Windows refuses in a file name.
    // Split on both separators and checked against WINDOWS' rules on every OS: the relative path comes from the client, a
    // Windows PC, so a Linux server holds it to the same rules (Path.GetInvalidFileNameChars on Linux names only NUL and /,
    // and Path.IsPathRooted there does not see C:\ or \\server as rooted; the ':' and leading-separator checks catch those).
    public static Result<string> SafeRelative(string relative)
    {
        var parts = relative.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0
               || Path.IsPathRooted(relative)
               || relative.StartsWith('\\') || relative.StartsWith('/')
               || relative.Contains(':')
               || parts.Any(p => p is "." or ".." || p.IndexOfAny(WindowsInvalidNameChars) >= 0 || p.EndsWith('.') || p.EndsWith(' '))
            ? Result.Failure<string>($"The folder {relative} is not a plain path under the root.")
            : Path.Combine(parts);
    }

    // A branch name git would take and could not read as an option: the subset of git check-ref-format a branch from
    // `git rev-parse --abbrev-ref @{u}` has in practice (letters, digits, and . _ - / between them).
    public static Result<string> SafeBranch(string branch) =>
        branch.Length is > 0 and <= 200
        && !branch.StartsWith('-') && !branch.StartsWith('/') && !branch.EndsWith('/') && !branch.EndsWith('.')
        && !branch.Contains("..") && !branch.Contains("//") && !branch.EndsWith(".lock", StringComparison.Ordinal)
        && branch.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/')
            ? branch
            : Result.Failure<string>($"The branch name {branch} is not one the server will use.");

    // What Path.GetInvalidFileNameChars answers on Windows (the separators aside, which SafeRelative splits on): the
    // control characters, NUL included, and " < > | : * ?. Fixed here so the answer does not depend on the server's OS.
    static readonly char[] WindowsInvalidNameChars = [.. Enumerable.Range(0, 32).Select(c => (char)c), '"', '<', '>', '|', ':', '*', '?'];
}
