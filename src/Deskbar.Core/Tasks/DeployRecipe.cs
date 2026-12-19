namespace Deskbar.Core.Tasks;

// A DEPLOY RECIPE: HOW DESKBAR CHECKS A TASK'S DEPLOY ITSELF, WITH NO SESSION (Deskbar task 30a1e404, spec
// docs/superpowers/specs/2026-11-29-deploy-recipes-design.md).
//
// WHY. A deploy check used to wake the task's own Claude session (DeployWaits, SessionBriefing.DeployCheck), and each
// wake resends that session's whole conversation: $2 to $4 a check, measured on 2026-11-29. Most checks are one
// mechanical question: does the commit the app reports hold the merge? Deskbar can answer that with one HTTP GET of the
// page the app reports its commit on and the GitHub compare it already runs for its own builds (GitHubCli.Arrival). So
// a session that knows such a page hands the check over (`task deploy-check <url> --session <id>`) and stops, and
// DeployRecipeWatch does the rest for nothing.
//
// One recipe per task: setting it again replaces it (TaskBoard.SetDeployRecipe). It stays on the task once matched or
// dropped, as the record of what was checked and for the "used before in this repository" list (DeployRecipes.UsedBefore).
// The rules (what a recipe may be, when it matches, when it is dropped) are in DeployRecipes; this file is the data.

/// <summary>
/// Where a recipe stands: <see cref="Live"/> while Deskbar still checks it, <see cref="Matched"/> once every page held
/// the merge, <see cref="Dropped"/> once Deskbar gave up on it (an hour of failures, or 24 hours without a match for a
/// deploy nobody hands over). A closed set of three records, so a switch over them needs no default.
/// </summary>
public abstract record DeployRecipeState
{
    // Only the three below derive from it.
    DeployRecipeState() { }

    /// <summary>Deskbar checks the pages every 5 minutes (DeployRecipeWatch).</summary>
    public sealed record Live : DeployRecipeState;

    /// <summary>Every page held the merge at <paramref name="At"/>; <paramref name="Evidence"/> names what was read.</summary>
    public sealed record Matched(DateTimeOffset At, string Evidence) : DeployRecipeState;

    /// <summary>Deskbar stopped checking at <paramref name="At"/>, for <paramref name="Reason"/>.</summary>
    public sealed record Dropped(DateTimeOffset At, string Reason) : DeployRecipeState;
}

/// <summary>
/// A task's deploy recipe (see the header): the pages whose body holds the running commit, the repository ("owner/name",
/// lower case like PullRequestLink.Key) whose merged pull requests the pages must hold, when the session handed it over,
/// and where it stands.
/// </summary>
public sealed record DeployRecipe(IReadOnlyList<string> Urls, string Repository, DateTimeOffset SetAt, DeployRecipeState State)
{
    /// <summary>Whether Deskbar still checks it (<see cref="DeployRecipeState.Live"/>).</summary>
    public bool IsLive => State is DeployRecipeState.Live;

    /// <summary>
    /// The commits the pages must hold too, lower case, none for most recipes (`--commit`, Deskbar-reports #144): the build
    /// a deploy pull request pins. A redeploy of a stacks pull request hands the check over while the task's own pull
    /// requests are already live, so they prove nothing about the redeploy; the pinned commit does. Each is compared with
    /// the page's commit in <see cref="Repository"/>, as a pull request's merge commit is.
    /// </summary>
    public IReadOnlyList<string> Commits { get; init; } = [];

    /// <summary>When Deskbar dropped it, or none while it is live or matched.</summary>
    public DateTimeOffset? DroppedAt => State is DeployRecipeState.Dropped dropped ? dropped.At : null;
}
