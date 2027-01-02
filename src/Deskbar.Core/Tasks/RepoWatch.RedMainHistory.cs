using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tasks;

// A MAIN THAT WENT GREEN WHILE NOBODY LOOKED (Deskbar-reports #222, 2027-01-02). The watch asks about a repository only
// while a task is in flight there, and about main's last four commits only (RecentFragment). personalized-health's main
// went red on 2026-12-29 at adfdbcb, on "tests / Tests (L3.1, L5.1, L6.2)". The fix's run passed that same job at 9b31df7
// an hour and a half later, and so did a08f820 on 12-30, but the fixing task was done by then and nobody was in flight.
// The next look, on 2027-01-02, came just after four merges: the newest pass of that job was now the fifth commit down, and
// the one test job in sight was "tests / Tests (L6.2)", still running, which says nothing of L3.1 and L5.1 when it passes
// (Covers). So the saved red main was carried on, and its fix was given to a task that had nothing to do with it.
//
// So when the red commit is no longer among the last four, one more request reads main's last hundred commits
// (HistoryQuery), and a red main that has been green since then ends there (GreenBelow). While the red commit is still in
// sight the four commits hold everything that ran on it or above it, and nothing more is asked.
//
// THE COST, measured 2027-01-02 on personalized-health: 1 point and 2.7 seconds for a hundred commits without the checks'
// steps, 16 points with them. So the steps are not asked, and a cancelled check there may hide a failure
// (MainCheck.CancelledUnread). A red main whose every pass is more than a hundred commits down stays until its check
// passes again, as before.
public static partial class RepoWatch
{
    /// <summary>
    /// Whether main's history must be read before <see cref="Poll"/> can judge the repository's red main: its red commit is
    /// older than the commits the answer has, nothing fails in them, and they do not show it green by themselves.
    /// </summary>
    public static bool NeedsHistory(RepoWatchState state, string repository, IReadOnlyList<PullFacts> facts) =>
        state.RedMains.TryGetValue(repository.ToLowerInvariant(), out var red)
        && facts.Select(f => f.Main).LastOrDefault(m => m.HasValue) is { HasValue: true } main
        && main.Value.Branch == red.Branch
        && Depth(main.Value, red.Head) == int.MaxValue
        && FailedOn(main.Value).Count == 0
        && !GreenFor(red, main.Value);

    /// <summary>The facts with main's history on them.</summary>
    public static IReadOnlyList<PullFacts> WithHistory(IReadOnlyList<PullFacts> facts, IReadOnlyList<RecentCommit> history) =>
        facts.Select(f => f with { Main = f.Main.Map(m => m with { History = history.ToValueList() }) }).ToArray();

    // The passes further down main that ended this red main; none while it has not ended there. EVERY red check must have
    // passed since (EndedBy), where GreenFor is content with one: its other rule for the rest, that nothing fails on main,
    // is about the last four commits, and a failure of the second check can sit deeper than that. For the same reason no
    // OTHER check may have failed since the oldest of those passes and not passed again (review finding): main is red on
    // that one, however many docs-only merges lie on top of it.
    static IReadOnlyList<MainCheck> GreenBelow(RedMain red, MainFacts main)
    {
        var runs = main.History.Index().SelectMany(x => x.Item.Checks.Select(c => (x.Index, Check: c with { Commit = x.Item.Oid }))).ToArray();
        var ends = red.Checks.Select(check => EndedBy(red, main, runs, check)).ToArray();
        return ends.Length > 0 && ends.All(e => e.HasValue)
            && !runs.Any(r => r.Check.State == CheckState.Failed && r.Index <= ends.Max(e => e.Value.Index) && !PassedAfter(runs, r))
                ? ends.Select(e => e.Value.Check).Distinct().ToArray()
                : [];
    }

    // Whether a commit above this run's passed what it ran.
    static bool PassedAfter(IReadOnlyList<(int Index, MainCheck Check)> runs, (int Index, MainCheck Check) run) =>
        runs.Any(r => r.Index < run.Index && r.Check.State == CheckState.Passed && Covers(r.Check.Name, run.Check.Name));

    // The newest pass of a red check on the first red commit or above it. None when a run of the same check at the pass's
    // own commit or a newer one failed, or may have (CancelledUnread), unless a pass newer than THAT run covers it: the
    // usual burst, where each merge cancels the run before it and the last one passes.
    // None either while the check runs again on the newest red commit or below it, above the pass (review finding): that
    // rerun hides the failure it repeats. One running above the red commit holds nothing back, unlike StillRunning: if it
    // fails, main goes red afresh, with the merge that broke it as the culprit.
    // The commits come newest first, so a lower index is newer. A red commit older than the whole history leaves all of it.
    static Maybe<(int Index, MainCheck Check)> EndedBy(RedMain red, MainFacts main, IReadOnlyList<(int Index, MainCheck Check)> runs, string check)
    {
        int IndexOf(string oid) => main.History.Index().Where(x => x.Item.Oid == oid).Select(x => x.Index).DefaultIfEmpty(int.MaxValue).First();
        var (first, latest) = (IndexOf(red.Since), IndexOf(red.Head));
        return runs
            .Where(p => p.Index <= first && p.Check.State == CheckState.Passed && Covers(p.Check.Name, check))
            .Take(1)
            .Where(p => !runs.Any(r => r.Index <= p.Index && Overlaps(r.Check.Name, check) && !PassedAfter(runs, r)
                && (r.Check.State == CheckState.Failed || r.Check.CancelledUnread
                    || r.Check is { State: CheckState.Running, AwaitsApproval: false } && r.Index >= latest)))
            .Select(Maybe.From)
            .FirstOrDefault();
    }

    /// <summary>The GraphQL text asking for the checks of main's last hundred commits, without their steps (see the cost above).</summary>
    public static string HistoryQuery(PullRequestLink link) =>
        $"{{ repository(owner: \"{link.Owner}\", name: \"{link.Repo}\") {{ defaultBranchRef {{ target {{ ... on Commit {{ "
        + "history(first: 100) { nodes { oid statusCheckRollup { contexts(first: 15) { nodes { __typename "
        + "... on CheckRun { name status conclusion detailsUrl " + RunEventFragment + " } "
        + "... on StatusContext { context state targetUrl } } } } } } } } } } }";

    /// <summary>The commits in the answer to <see cref="HistoryQuery"/>, newest first; a failure when it has none.</summary>
    public static Result<IReadOnlyList<RecentCommit>> ParseHistory(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("repository", out var repository) && repository.ValueKind == JsonValueKind.Object
                && repository.TryGetProperty("defaultBranchRef", out var branch) && branch.ValueKind == JsonValueKind.Object
                && branch.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.Object
                && RecentOf(target) is { Count: > 0 } commits
                    ? Result.Success(commits)
                    : Result.Failure<IReadOnlyList<RecentCommit>>($"gh gave no history: {json}");
        }
        catch (JsonException e)
        {
            return Result.Failure<IReadOnlyList<RecentCommit>>($"gh's answer is not JSON: {e.Message}");
        }
    }
}
