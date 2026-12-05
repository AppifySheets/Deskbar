using System.IO;
using CSharpFunctionalExtensions;

namespace Deskbar.Windows.Claude;

// RUNS GIT FOR THE WORKTREE SWEEP (Deskbar task f3a15645, WorktreeCleanup in the app; the rules are WorktreeSweep in Core).
//
// IGit is the seam: the sweep takes an IGit, so a test can hand it a fake runner (git failing mid-sweep is a review focus
// of the plan: the worktree is then reported kept with git's message and the sweep goes on). GitCli is the real one.
public interface IGit
{
    /// <summary>
    /// Runs <c>git &lt;arguments&gt;</c> in <paramref name="repoOrWorktree"/> and returns its stdout, or a failure carrying
    /// git's own message (non-zero exit, timeout, git not found).
    /// </summary>
    Task<Result<string>> Run(string repoOrWorktree, params string[] arguments);

    /// <summary>The same with its own time limit, for the one step that honestly takes long (`worktree remove --force` of a huge folder).</summary>
    Task<Result<string>> Run(string repoOrWorktree, TimeSpan timeout, params string[] arguments);
}

// git is run through ClaudeCli with git.exe as the program, as GitHubCli does with gh.exe: ClaudeCli is a general "run a
// program, read stdout, bound the time" runner whose Claude-specific parts (default program, stripped variables) mean
// nothing to git. Found fresh on every run, for the reason GitHubCli.Find gives: a git installed while Deskbar runs is used
// from the next run on, so a miss is never cached.
public sealed class GitCli : IGit
{
    // Sixty seconds, not the twenty gh gets: a `git fetch` over a slow link, or a `worktree remove --force` of a folder
    // holding gigabytes of build output, honestly takes that long (the plan's Task 6).
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public Task<Result<string>> Run(string repoOrWorktree, params string[] arguments) =>
        Run(repoOrWorktree, Timeout, arguments);

    public Task<Result<string>> Run(string repoOrWorktree, TimeSpan timeout, params string[] arguments) =>
        Find() is { HasValue: true } git
            ? new ClaudeCli(git.Value).Run(arguments, repoOrWorktree, timeout)
            : Task.FromResult(Result.Failure<string>("git.exe is not on the PATH or in %ProgramFiles%\\Git\\cmd"));

    /// <summary>
    /// The full path of git.exe: on Deskbar's own PATH, then the user's and the machine's as the registry holds them now
    /// (ToolLocator.SearchFolders), then the folder Git for Windows installs its launcher in. None when it is in none.
    /// </summary>
    public static Maybe<string> Find() =>
        ToolLocator.SearchFolders()
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd"))
            .Select(folder => Path.Combine(folder, "git.exe"))
            .TryFirst(File.Exists);
}
