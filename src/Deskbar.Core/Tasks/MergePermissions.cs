using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A MERGE THE USER CANNOT MAKE IS NOT A QUESTION FOR THE USER (task 4d890f8c, 2026-12-08). A user, 2026-12-08, with a
// screenshot: a task that only waited for the repository's owner to merge its pull request read "Waits for your answer".
// Its session had opened the pull request in a repository where the user may only read, then run `task ask` with "Wait
// for the owner to merge [#18](...), or tell him it is there. Nothing else is needed from you." Every ask is drawn as
// waiting on the user, and the stall rule (StalledTasks) woke a session that asked nothing every 15 minutes with "the
// next move is the user's (a pull request they merge ...): run task ask", so both roads led to the ask.
//
// GitHub knows who can merge: `gh api repos/<owner>/<repo> --jq .permissions` answers {"admin":false,"maintain":false,
// "pull":true,"push":false,"triage":false} for a user with read access only, and "push":true in a repository they may
// push to, where "Merge [#795](...), or leave it for the owner" is a real choice that must stay as it is. The pull request's own
// REST answer does not carry it (measured: `.base.repo.permissions` is null there), so it is one more call, per
// repository and not per pull request.
//
// THE FACT: "the user cannot merge in repository R", only when GitHub said `push` is false. Unknown (gh missing, signed
// out, offline, not asked yet), a failed look, a missing field and true all read as "can merge", which is how Deskbar
// behaved before, so a machine without gh and a repository's owner see no change at all. RunningChangeWatch asks it once
// per repository per Deskbar run, in the look it already makes for the pull requests of open tasks, and TaskService keeps
// the answers in memory only (CanMerge), as the watches keep their other facts: a restart asks again.
//
// WHAT READS IT:
//   * AskedPullRequests.WaitsOnOthersMerge (rule 1): a waiting task's merge-only question about its own open pull
//     requests in such a repository is taken back by Deskbar (PullRequestWatch), or never raised (`task ask`'s reply).
//   * TaskService.Stalled (rule 2, Awaits below): a task in progress whose own pull request is open in such a repository
//     is quiet on purpose, and the stall rule neither asks its session nor hands it back.
public static class MergePermissions
{
    /// <summary>The REST path of a pull request's repository, <c>repos/o/r</c>, which <c>gh api</c> asks with <see cref="RestJq"/>.</summary>
    public static string RestPath(PullRequestLink link) => $"repos/{link.Owner}/{link.Repo}";

    /// <summary>The jq that keeps only the signed-in user's permissions from GitHub's REST answer for a repository.</summary>
    public const string RestJq = ".permissions";

    /// <summary>
    /// What <c>gh api repos/o/r --jq .permissions</c> printed, read: whether the signed-in user may push (and so merge).
    /// Measured on 2026-12-08: <c>{"admin":false,"maintain":false,"pull":true,"push":false,"triage":false}</c>. Anything
    /// else (no object, no boolean <c>push</c>, jq's <c>null</c> when the answer had no permissions, not JSON) is a
    /// failure, never a guess, so it reads as unknown.
    /// </summary>
    public static Result<bool> ParsePush(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("push", out var push)
                && push.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? push.GetBoolean()
                    : Result.Failure<bool>($"gh gave no push permission: {json.Trim()}");
        }
        catch (JsonException e)
        {
            return Result.Failure<bool>($"gh's answer is not JSON: {e.Message}");
        }
    }

    /// <summary>
    /// The repositories still to be asked about, one link standing for each: those of <paramref name="links"/> whose
    /// permission <paramref name="canMerge"/> does not know yet, each once, in the order they first appear.
    /// </summary>
    public static IReadOnlyList<PullRequestLink> ToAsk(IEnumerable<PullRequestLink> links, Func<PullRequestLink, Maybe<bool>> canMerge) =>
        links.DistinctBy(link => link.Repository).Where(link => canMerge(link).HasNoValue).ToArray();

    /// <summary>
    /// Whether the user is known not to be able to merge <paramref name="link"/>: GitHub said push is false for its
    /// repository. Unknown and true are both no.
    /// </summary>
    public static bool CannotMerge(PullRequestLink link, Func<PullRequestLink, Maybe<bool>> canMerge) =>
        canMerge(link) is { HasValue: true, Value: false };

    /// <summary>
    /// Rule 2: whether a task waits for a merge the user cannot make: one of its own pull requests (TaskItem.PullRequests)
    /// is known open by <paramref name="stateOf"/> (TaskService.StateOf) in a repository the user is known not to be able
    /// to merge in. The stall rule leaves such a task alone (TaskService.Stalled). Unknown is never open, and never "cannot".
    /// </summary>
    public static bool Awaits(TaskItem task, Func<PullRequestLink, Maybe<PullRequestState>> stateOf, Func<PullRequestLink, Maybe<bool>> canMerge) =>
        task.PullRequests.Any(link => stateOf(link) is { HasValue: true, Value: PullRequestState.Open } && CannotMerge(link, canMerge));
}
