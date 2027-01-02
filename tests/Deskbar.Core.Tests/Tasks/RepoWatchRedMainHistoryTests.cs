using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// A main that went green while nobody looked (Deskbar-reports #222, RepoWatch.RedMainHistory.cs), with the commits and the
// job names of personalized-health's main between 2026-12-29 and 2027-01-02.
public sealed class RepoWatchRedMainHistoryTests
{
    static readonly DateTimeOffset Now = new(2027, 1, 2, 11, 2, 0, TimeSpan.Zero);
    const string Repository = "appifysheets/deskbar";
    const string Wide = "tests / Tests (L3.1, L5.1, L6.2)";
    const string Narrow = "tests / Tests (L6.2)";
    static readonly PullRequestLink Pr1 = new("AppifySheets", "Deskbar", 1);

    static RecentCommit Commit(string oid, params MainCheck[] checks) => new(oid, checks.ToValueList());

    static MainCheck Check(string name, CheckState state) => new(name, "https://x/job", state);

    // A cancelled check in an answer without steps: it may have failed first.
    static MainCheck Cancelled(string name) => Check(name, CheckState.Other) with { CancelledUnread = true };

    // One task in flight, which never had anything to do with the red main.
    static (TaskBoard Board, Guid Id) Board()
    {
        var made = TaskBoard.Empty.Create("Bystander", Maybe<Guid>.None, new TaskSession("s1", @"C:\x", Now, Maybe<DateTimeOffset>.None), Now, Guid.NewGuid()).Value;
        return (made.Board.AddPullRequest(made.Task.Id, Pr1, Now).Value, made.Task.Id);
    }

    // Red since 29 December, its owner long gone, and the bystander on the waiting list, as in the report.
    static RepoWatchState Red(Guid told, params string[] checks) => RepoWatchState.Empty with
    {
        RedMains = new Dictionary<string, RedMain>
        {
            [Repository] = new RedMain("main", "adfdbcb", checks.ToValueList(), "https://x/red", Now.AddDays(-4))
                { Head = "adfdbcb", Owner = Guid.NewGuid(), Told = [new StoodDown(told, Pr1)] },
        },
    };

    // Main as the look of 2027-01-02 saw it: four fresh merges on top, one of them running the narrower job.
    static MainFacts Seen(CheckState narrow) => new("main", "3b3ccf3", [Check(Narrow, narrow) with { Commit = "0456ea7" }])
    {
        Recent = [Commit("3b3ccf3"), Commit("0456ea7", Check(Narrow, narrow)), Commit("ad2117d"), Commit("d8a5031")],
    };

    static IReadOnlyList<PullFacts> Facts(MainFacts main) =>
        [new PullFacts(Pr1, PullRequestState.Open, Mergeable.Mergeable, "main", "base1", Maybe<string>.None) { HeadCommit = "h1", Checks = HeadChecks.Pending, Main = main }];

    // The commits below those four, down to the one before the break.
    static IReadOnlyList<RecentCommit> History(CheckState narrow, params RecentCommit[] below) =>
        [.. Seen(narrow).Recent, .. below];

    static readonly RecentCommit[] Report =
    [
        Commit("a08f820", Check(Wide, CheckState.Passed)),
        Commit("63860b3", Check(Narrow, CheckState.Passed)),
        Commit("3ee6228", Cancelled(Narrow)),
        Commit("9b31df7", Check(Wide, CheckState.Passed)),
        Commit("adfdbcb", Cancelled(Wide)),
        Commit("f5e1aea", Check(Wide, CheckState.Passed)),
    ];

    static RepoWatchStep Poll(RepoWatchState state, TaskBoard board, IReadOnlyList<PullFacts> facts) =>
        RepoWatch.Poll(state, board, Repository, facts, Now);

    // The report: whether the newest merge's narrower job still runs or has passed, main was green at a08f820 and nobody
    // is given the fix. Only the one told to wait hears it.
    [Theory]
    [InlineData(CheckState.Running)]
    [InlineData(CheckState.Passed)]
    public void AMainThatWentGreenBelowTheLastFourCommitsIsGreen(CheckState narrow)
    {
        var (board, id) = Board();
        var state = Red(id, Wide);
        var facts = Facts(Seen(narrow));
        Assert.True(RepoWatch.NeedsHistory(state, "AppifySheets/Deskbar", facts));

        var step = Poll(state, board, RepoWatch.WithHistory(facts, History(narrow, Report)));

        Assert.Empty(step.State.RedMains);
        var text = Assert.Single(step.Nudges).Text;
        Assert.Contains($"Main is green again: {Wide} passed on main at a08f820.", text);
    }

    // What does not end it: a pass older than the break, one followed by a failure or by a cancelled run that may have
    // failed, one of two red checks that never passed since, another check that failed since, and a rerun of the red one
    // that has yet to finish.
    [Theory]
    [InlineData("only before the break", false)]
    [InlineData("failed after the pass", false)]
    [InlineData("maybe failed after the pass", false)]
    [InlineData("failed after the pass, then passed", true)]
    [InlineData("the other red check never passed", false)]
    [InlineData("another check failed after the pass", false)]
    [InlineData("another check failed before the pass", true)]
    [InlineData("the newest red commit runs again", false)]
    [InlineData("a newer commit runs it", true)]
    public void OnlyAPassThatStillStandsEndsTheRedMain(string history, bool green)
    {
        var (board, id) = Board();
        RecentCommit red = Commit("adfdbcb", Cancelled(Wide)), pass = Commit("9b31df7", Check(Wide, CheckState.Passed));
        RecentCommit[] below = history switch
        {
            "only before the break" => [red, Commit("f5e1aea", Check(Wide, CheckState.Passed))],
            "failed after the pass" => [Commit("c0fa64e", Check("tests / Tests (L3.1)", CheckState.Failed)), pass, red],
            "maybe failed after the pass" => [Commit("c0fa64e", Cancelled("tests / Tests (L3.1)")), pass, red],
            "failed after the pass, then passed" => [Commit("4ba1ac6", Check("tests / Tests (L3.1)", CheckState.Passed)),
                Commit("c0fa64e", Check("tests / Tests (L3.1)", CheckState.Failed)), pass, red],
            "another check failed after the pass" => [Commit("c0fa64e", Check("deploy", CheckState.Failed)), pass, red],
            "another check failed before the pass" => [pass, Commit("545a2c7", Check("deploy", CheckState.Failed)), red],
            "the newest red commit runs again" => [Commit("redhead", Check(Wide, CheckState.Running)), pass, red],
            "a newer commit runs it" => [Commit("c0fa64e", Check(Wide, CheckState.Running)), Commit("redhead"), pass, red],
            _ => [pass, red],
        };
        var state = Red(id, history.StartsWith("the other") ? [Wide, "deploy"] : [Wide]);
        if (below.Any(c => c.Oid == "redhead"))
            state = state with { RedMains = new Dictionary<string, RedMain> { [Repository] = state.RedMains[Repository] with { Head = "redhead" } } };

        var step = Poll(state, board, RepoWatch.WithHistory(Facts(Seen(CheckState.Passed)), History(CheckState.Passed, below)));

        Assert.Equal(green, !step.State.RedMains.ContainsKey(Repository));
        Assert.Equal(green ? 1 : 0, step.Nudges.Count(n => n.Text.Contains("Main is green again")));
    }

    // The extra request is made only when it can change the answer.
    [Fact]
    public void TheHistoryIsAskedOnlyForARedCommitOutOfSight()
    {
        var (_, id) = Board();
        var seen = Seen(CheckState.Passed);

        Assert.False(RepoWatch.NeedsHistory(RepoWatchState.Empty, Repository, Facts(seen)));
        // The red commit is still among the last four.
        Assert.False(RepoWatch.NeedsHistory(Red(id, Wide), Repository, Facts(seen with { Recent = [.. seen.Recent.Take(3), Commit("adfdbcb")] })));
        // The last four show it green by themselves, or show it failing.
        Assert.False(RepoWatch.NeedsHistory(Red(id, Narrow), Repository, Facts(seen)));
        Assert.False(RepoWatch.NeedsHistory(Red(id, Wide), Repository, Facts(Seen(CheckState.Failed))));
        Assert.False(RepoWatch.NeedsHistory(Red(id, Wide), Repository, Facts(seen with { Branch = "trunk" })));
    }

    // As GitHub answers it: a pull request's own run is left out, and a cancelled check without steps is marked.
    [Fact]
    public void ParsesMainsHistory()
    {
        const string json = """
            {"data":{"repository":{"defaultBranchRef":{"target":{"history":{"nodes":[
            {"oid":"3b3ccf3","statusCheckRollup":null},
            {"oid":"a08f820","statusCheckRollup":{"contexts":{"nodes":[
            {"__typename":"CheckRun","name":"build","status":"COMPLETED","conclusion":"SUCCESS","detailsUrl":"https://x/1","checkSuite":{"workflowRun":{"event":"push"}}},
            {"__typename":"CheckRun","name":"tests","status":"COMPLETED","conclusion":"CANCELLED","detailsUrl":"https://x/2","checkSuite":{"workflowRun":{"event":"push"}}},
            {"__typename":"CheckRun","name":"pr","status":"COMPLETED","conclusion":"FAILURE","detailsUrl":"https://x/3","checkSuite":{"workflowRun":{"event":"pull_request"}}}]}}}]}}}}}}
            """;

        Assert.Equal(
            [
                Commit("3b3ccf3"),
                Commit("a08f820", new MainCheck("build", "https://x/1", CheckState.Passed), new MainCheck("tests", "https://x/2", CheckState.Other) { CancelledUnread = true }),
            ],
            RepoWatch.ParseHistory(json).Value);
        Assert.True(RepoWatch.ParseHistory("""{"data":{"repository":null}}""").IsFailure);
        Assert.Contains("history(first: 100)", RepoWatch.HistoryQuery(Pr1));
    }
}
