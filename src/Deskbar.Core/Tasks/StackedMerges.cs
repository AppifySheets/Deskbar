using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A STACKED PULL REQUEST RUNS WHEN THE PULL REQUEST THAT CARRIED IT RUNS (Deskbar task c8383208, 2026-12-16).
//
// WHAT WENT WRONG. Deskbar decides that a merged pull request runs by asking GitHub whether the running commit holds its
// MERGE COMMIT (`compare/<merge>...<running>`, GitHubCli.Arrival; RunningChanges' header). That holds for a pull request
// merged into the default branch. A STACKED one, merged into another feature branch, has its merge commit on that branch,
// and when the branch then reaches main by "Rebase and merge" or a squash, main gets new commits and the merge commit is
// never in it. Measured on iam.ge: personalized-health #1065 merged into feat/insurance-requests as 3899be8; #1063 then
// took that branch to main, rebased; compare 3899be8...c453122 (the portal's running commit) says "diverged", for ever.
// Task f3641dcf records #1063 and #1065, so its deploy recipe never matched, and after 24 hours it was dropped, ten minutes
// after the redeploy that did carry the change.
//
// THE RULE. When the merge commit is not in the running commit and the pull request's base is not its repository's
// default branch, Deskbar looks for a CARRIER: a merged pull request whose head is that base branch, merged at or after
// the stacked one (an earlier one cannot have carried it). Every such candidate is tried, earliest first, and the stacked
// pull request runs when any one's merge commit is in the running commit; a candidate that is itself stacked is followed
// the same way, up to Depth links. No carrier merged yet means the change has not reached the default branch: not
// running, which is true. A carrier that cannot be looked up (GitHub refuses, an answer not as measured) also counts as
// not running, what Deskbar said before it followed carriers, so a passing error never turns a waiting deploy check into
// a failing one that is dropped after an hour (review finding).
// A pull request merged into the default branch is never followed, and one whose merge commit is already in the running
// commit (the branch reached main by a merge commit) is never followed either, so nothing else costs a call more.
public static class StackedMerges
{
    /// <summary>How many carriers a stacked pull request is followed through before Deskbar gives up and says not running.</summary>
    public const int Depth = 5;

    /// <summary>
    /// The branch a pull request was merged into, when that is not its repository's default branch: read from the REST
    /// answer reshaped by AskedPullRequests.RestJq, whose <c>base</c> and <c>defaultBranch</c> carry the two. None when
    /// the base is the default branch, when either is missing (an answer from before they were asked) or the JSON is bad.
    /// </summary>
    public static Maybe<string> StackedOn(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return Text(root, "base") is { HasValue: true } on && Text(root, "defaultBranch") is { HasValue: true } main && on.Value != main.Value
                ? on
                : Maybe<string>.None;
        }
        catch (JsonException)
        {
            return Maybe<string>.None;
        }
    }

    /// <summary>
    /// The REST path of the closed pull requests whose head is <paramref name="branch"/> in the pull request's repository:
    /// the candidates to have carried it. GitHub's <c>head</c> filter takes "owner:branch" (measured 2026-12-16 with
    /// feat/insurance-requests: a slash in the branch needs no escaping, but other characters might, so it is escaped).
    /// </summary>
    public static string CarriersPath(PullRequestLink link, string branch) =>
        $"repos/{link.Owner}/{link.Repo}/pulls?state=closed&head={link.Owner}:{Uri.EscapeDataString(branch).Replace("%2F", "/")}&per_page=30";

    /// <summary>The jq that keeps only the merged candidates of <see cref="CarriersPath"/>, with what <see cref="ParseCarriers"/> reads.</summary>
    public const string CarriersJq =
        "[.[] | select(.merged_at != null) | {number, mergedAt: .merged_at, mergeCommit: .merge_commit_sha, base: .base.ref, defaultBranch: .base.repo.default_branch}]";

    /// <summary>
    /// The candidates <see cref="CarriersJq"/> printed, measured 2026-12-16 as
    /// <c>[{"base":"main","defaultBranch":"main","mergeCommit":"45bc2491...","mergedAt":"2026-12-13T08:24:36Z","number":1063}]</c>.
    /// A failure for anything else, never a guess.
    /// </summary>
    public static Result<IReadOnlyList<Carrier>> ParseCarriers(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return Result.Failure<IReadOnlyList<Carrier>>($"GitHub's list of carriers is not an array: {json}");
            var carriers = document.RootElement.EnumerateArray()
                .Select(e => (Number: e.TryGetProperty("number", out var n) && n.TryGetInt32(out var number) ? number : 0,
                    MergedAt: Text(e, "mergedAt").Bind(t => DateTimeOffset.TryParse(t, out var at) ? Maybe.From(at) : Maybe<DateTimeOffset>.None),
                    Commit: Text(e, "mergeCommit"), Base: Text(e, "base"), Main: Text(e, "defaultBranch")))
                .ToArray();
            return carriers.All(c => c.Number > 0 && c.MergedAt.HasValue && c.Commit.HasValue && c.Base.HasValue && c.Main.HasValue)
                ? Result.Success<IReadOnlyList<Carrier>>(carriers
                    .Select(c => new Carrier(c.Number, c.MergedAt.Value, c.Commit.Value, c.Base.Value, c.Main.Value)).ToArray())
                : Result.Failure<IReadOnlyList<Carrier>>($"GitHub's list of carriers lacks a field: {json}");
        }
        catch (JsonException e)
        {
            return Result.Failure<IReadOnlyList<Carrier>>($"GitHub's list of carriers is not JSON: {e.Message}");
        }
    }

    /// <summary>
    /// The candidates that may have carried a pull request merged at <paramref name="mergedAt"/>: those merged at or after
    /// it, earliest first (see THE RULE). With no merge time known, all of them. The pull request runs when ANY of them
    /// carries it into the running commit (review finding: a branch merged first into a staging branch, then into main,
    /// has a stacked first candidate that leads nowhere, and only the second holds it).
    /// </summary>
    public static IReadOnlyList<Carrier> CarriersOf(IReadOnlyList<Carrier> candidates, Maybe<DateTimeOffset> mergedAt) =>
        candidates
            .Where(c => mergedAt.HasNoValue || c.MergedAt >= mergedAt.Value)
            .OrderBy(c => c.MergedAt)
            .ToArray();

    // WHO TAKES A BRANCH ON (Deskbar-reports #179, RepoWatch.Stacked.cs). The carriers above are asked about a change that
    // may already run, so only merged ones count. The repository watch asks at the moment of the merge, when the base
    // branch's own pull request is usually still open, so its takers are the open and the merged ones.

    /// <summary>The REST path of every pull request whose head is <paramref name="branch"/>, as <see cref="CarriersPath"/> but open ones too.</summary>
    public static string TakersPath(PullRequestLink link, string branch) =>
        CarriersPath(link, branch).Replace("?state=closed&", "?state=all&");

    /// <summary>The jq that keeps the open and the merged of <see cref="TakersPath"/>, with what <see cref="ParseTakers"/> reads.</summary>
    public const string TakersJq =
        """[.[] | select(.state == "open" or .merged_at != null) | {number, mergedAt: .merged_at, base: .base.ref}]""";

    /// <summary>What <see cref="TakersJq"/> printed, e.g. <c>[{"base":"main","mergedAt":null,"number":819}]</c>. A failure for anything else.</summary>
    public static Result<IReadOnlyList<Taker>> ParseTakers(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return Result.Failure<IReadOnlyList<Taker>>($"GitHub's list of takers is not an array: {json}");
            var takers = document.RootElement.EnumerateArray()
                .Select(e => (Number: e.TryGetProperty("number", out var n) && n.TryGetInt32(out var number) ? number : 0,
                    MergedAt: Text(e, "mergedAt").Bind(t => DateTimeOffset.TryParse(t, out var at) ? Maybe.From(at) : Maybe<DateTimeOffset>.None),
                    Base: Text(e, "base")))
                .ToArray();
            return takers.All(t => t.Number > 0 && t.Base.HasValue)
                ? Result.Success<IReadOnlyList<Taker>>(takers.Select(t => new Taker(t.Number, t.MergedAt, t.Base.Value)).ToArray())
                : Result.Failure<IReadOnlyList<Taker>>($"GitHub's list of takers lacks a field: {json}");
        }
        catch (JsonException e)
        {
            return Result.Failure<IReadOnlyList<Taker>>($"GitHub's list of takers is not JSON: {e.Message}");
        }
    }

    /// <summary>
    /// The pull request that takes a branch on with a change merged into it at <paramref name="mergedAt"/>: one into
    /// <paramref name="defaultBranch"/> before any other (a branch may go to staging as well, which ships nothing), then one
    /// merged since before an open one, the oldest first. None when there is none, and None when the branch was already
    /// merged into the same place, or into the default branch, BEFORE that change: a branch that outlives its own merge is a
    /// lasting one (develop, a release branch), which a repository may release from on purpose, so its merges are not made
    /// to wait for the next one.
    /// </summary>
    public static Maybe<Taker> TakerOf(IReadOnlyList<Taker> takers, DateTimeOffset? mergedAt, string defaultBranch)
    {
        bool Before(Taker t) => mergedAt is { } at && t.MergedAt.HasValue && t.MergedAt.Value < at;
        return takers
            .Where(t => !Before(t))
            .OrderBy(t => t.Base == defaultBranch ? 0 : 1)
            .ThenBy(t => t.MergedAt.HasValue ? 0 : 1)
            .ThenBy(t => t.MergedAt.GetValueOrDefault())
            .ThenBy(t => t.Number)
            .TryFirst()
            .Where(found => !takers.Any(t => Before(t) && (t.Base == defaultBranch || t.Base == found.Base)));
    }

    static Maybe<string> Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? Maybe.From(text)
            : Maybe<string>.None;
}

/// <summary>
/// A merged pull request that took a branch into another (StackedMerges): its number, when it merged, its merge commit,
/// the branch it merged into and its repository's default branch.
/// </summary>
public sealed record Carrier(int Number, DateTimeOffset MergedAt, string MergeCommit, string Base, string DefaultBranch)
{
    /// <summary>Whether it merged into a branch other than the default one, so it is followed in turn.</summary>
    public bool Stacked => Base != DefaultBranch;
}

/// <summary>
/// A pull request whose head is some branch, so it takes that branch on (StackedMerges.TakerOf): its number, when it
/// merged (None while open) and the branch it goes into.
/// </summary>
public sealed record Taker(int Number, Maybe<DateTimeOffset> MergedAt, string Base);
