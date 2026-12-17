using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// MERGE IS ENOUGH: A PER-REPOSITORY SETTING THAT ENDS A CHANGE AT ITS MERGE (Deskbar#1409, 2026-12-16).
//
// WHY. The briefing's order after a merge is released, deployed, done, and a Done task whose merged pull request was
// never reported deployed keeps the hollow ring (RunningChanges). That fits an app Deskbar's session can watch run, but
// not a repository whose merge is all the session can do: gepha-geo/stock's main build publishes an image, and putting
// it in front of users is a separate deploy pull request in gepha-geo/stock-deploy that Petre merges himself. Every
// stock task still had to report `task deployed` (or `deployed --unknown`, with a reason, each time) before `task done`,
// and the done task showed the hollow ring until it did.
//
// WHAT IT DOES. A repository in AppState.MergeIsEnoughRepos ("owner/name", lower case) needs no deploy step: a merged
// pull request of it counts as the end of the change. So, for its pull requests,
//   * RunningChanges.StageOf counts a merged one as running: the full disc, no hollow ring, no "Mark deployed";
//   * the deploy waits and notices (DeployNotices, DeployWaits, DeployRecipes.Unreported) leave it out, through
//     TaskService.NeedsNoDeployReport, the predicate that already left out Deskbar's own repository;
//   * the session's texts (the briefing's own-task line, the Stop hook's parked nudge, Reevaluate, the stalled ask and
//     the repository watch's "runs finished" nudge) say that the merge is enough there (Line).
// Rules here are pure: the set comes in as an argument, read fresh from state.json by the caller each time.
//
// WHAT IT DOES NOT DO. Deskbar's own repository keeps checking the running build: a merge there is not running here
// until the release is installed, and RunningChanges decides that before this rule is asked. A task with pull requests
// in a switched and an unswitched repository still owes the deploy of the unswitched one: the rule is per pull request.
// A deploy pull request (`task pr --deploy`) is the task's change as always; the switch covers its repository only if
// that repository is switched too.
public static class MergeIsEnough
{
    /// <summary>One "owner/name", trimmed and lower case, or why it is not one (TeamIntake.Repo's rule).</summary>
    // Deskbar's own repository is refused (review finding): its merges are decided by the running build whatever the
    // switch says, so the texts would tell its sessions "done at the merge" while the ring waits for the release.
    public static Result<string> Key(string text) =>
        TeamIntake.Repo(text).Map(repo => repo.ToLowerInvariant())
            .Ensure(repo => repo != $"{RunningBuild.DeskbarOwner}/{RunningBuild.DeskbarRepo}".ToLowerInvariant(),
                "Deskbar's own repository ends a change at its release, which Deskbar checks against the build it runs.");

    /// <summary>
    /// The stored list with <paramref name="key"/> (already a <see cref="Key"/>) switched on or off: added at the end, or
    /// taken out. The same list object when nothing changes, so the caller can skip the save.
    /// </summary>
    public static IReadOnlyList<string> With(IReadOnlyList<string> repos, string key, bool on) =>
        on == repos.Contains(key, StringComparer.OrdinalIgnoreCase) ? repos
        : on ? [.. repos, key]
        : repos.Where(r => !string.Equals(r, key, StringComparison.OrdinalIgnoreCase)).ToArray();

    /// <summary>Whether <paramref name="link"/>'s repository is switched on (any case in the stored list).</summary>
    public static bool Covers(IReadOnlyCollection<string> repos, PullRequestLink link) =>
        repos.Contains(link.Repository, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The switched-on repositories a task works in, in a fixed order, each once: those of its recorded pull requests
    /// (its own and its deploy ones) and <paramref name="folderRepo"/>, the session folder's origin when the caller knows
    /// it (a session starting before it opened any pull request). Empty when none is switched on.
    /// </summary>
    public static IReadOnlyList<string> Of(TaskItem task, IReadOnlyCollection<string> repos, Maybe<string> folderRepo = default) =>
        DeployNotices.Recorded(task).Select(p => p.Repository)
            .Concat(folderRepo.HasValue ? [folderRepo.Value.ToLowerInvariant()] : [])
            .Where(r => repos.Contains(r, StringComparer.OrdinalIgnoreCase))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// What a session reads about the switch for <paramref name="repos"/> (from <see cref="Of"/>), as one line; "" for
    /// none, so a caller can append it unconditionally. It replaces the deployed step for those repositories only.
    /// </summary>
    // Report #128 (Deskbar-reports, task c10f6305): the line also says "no task ask --deploy". Before, it said only "no
    // task deployed", and a stock session read the stalled ask's "only the user's deploy is left: --deploy" bullet next to
    // it and put a deploy hand-over on the board for a repository that deploys itself every night.
    public static string Line(IReadOnlyList<string> repos) =>
        repos.Count == 0 ? ""
        : $"Merge is enough in {string.Join(", ", repos)} (a per-repository setting): a merged pull request there needs no deploy step, no {SessionBriefing.Shim} task deployed and no {SessionBriefing.Shim} task ask --deploy. "
          + $"When all your pull requests are in such repositories, run {SessionBriefing.Shim} task done once they are merged (and released, if the repository has a release step).";

    /// <summary>
    /// Whether the task's whole change ends at its merge: every pull request it records (its own and its deploy ones) is
    /// in a switched repository, or, when it records none, <paramref name="folderRepo"/> (the session folder's origin) is.
    /// A task with nothing recorded and no folder repository known is not covered: nothing says where its change lives.
    /// </summary>
    // WHY (report #128, task c10f6305): such a task has no deploy for the user to make, so `task ask --deploy` is refused
    // for it (RemoteControl.ClaudeHook's NotAsked). "Every", not "any": a task with a stock pull request and a stock-deploy
    // one still owes the stock-deploy merge, which is a person's step and a fair hand-over. The folder counts only when
    // nothing is recorded, as for a review-only task on a colleague's pull request (the report's case, stock#754).
    public static bool EndsAtMerge(TaskItem task, IReadOnlyCollection<string> repos, Maybe<string> folderRepo = default) =>
        DeployNotices.Recorded(task).ToArray() is var recorded && recorded.Length > 0
            ? recorded.All(p => Covers(repos, p))
            : folderRepo.HasValue && repos.Contains(folderRepo.Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>The refusal a `task ask --deploy` gets on a task whose change ends at its merge (<see cref="EndsAtMerge"/>).</summary>
    public static string NoHandOverText(IReadOnlyList<string> repos) =>
        $"Not asked: merge is enough in {string.Join(", ", repos)} (a per-repository setting), so there is no deploy for the user to make and nothing to hand over. "
        + $"Once your pull requests are merged (and released, if the repository has a release step), run {SessionBriefing.Shim} task done --session <your session id> with what to try in the status line. "
        + "If the user does have to act on something else, ask that without --deploy.";
}
