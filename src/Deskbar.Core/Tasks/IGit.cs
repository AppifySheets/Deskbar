using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// RUNS GIT FOR THE WORKTREE SWEEP (Deskbar task f3a15645, WorktreeCleanup in the app; the rules are WorktreeSweep in Core).
//
// In Core, not beside GitCli in Deskbar.Windows, since the server role moved into Deskbar.Hosting (design
// docs/superpowers/specs/2026-12-12-linux-session-host-design.md, step 2): RemoteHosting runs git through it, and a Linux
// host hands it a runner of its own. IGit is the seam: the sweep takes an IGit, so a test can hand it a fake runner (git
// failing mid-sweep is a review focus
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
