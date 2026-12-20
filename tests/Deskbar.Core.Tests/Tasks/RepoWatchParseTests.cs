using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// The repository watch reads two gh answers (task c8e6967d, docs/superpowers/specs/2026-11-27-repo-watcher-design.md):
// one GraphQL answer per repository and `gh run list` per merge commit. Strings below are the shapes gh prints.
public sealed class RepoWatchParseTests
{
    static readonly PullRequestLink Pr12 = new("AppifySheets", "Deskbar", 12);
    static readonly PullRequestLink Pr13 = new("AppifySheets", "Deskbar", 13);

    [Fact]
    public void ParsesOpenConflictingPullRequest()
    {
        const string json = """
            {"data":{"repository":{"p12":{"state":"OPEN","mergeable":"CONFLICTING","baseRefName":"main",
            "baseRef":{"target":{"oid":"abc"}},"mergeCommit":null}}}}
            """;

        var facts = RepoWatch.ParseRepository([Pr12], json).Value.Single();

        Assert.Equal(Pr12, facts.Link);
        Assert.Equal(PullRequestState.Open, facts.State);
        Assert.Equal(Mergeable.Conflicting, facts.Mergeable);
        Assert.Equal("main", facts.BaseRef);
        Assert.Equal("abc", facts.BaseHead);
        Assert.True(facts.MergeCommit.HasNoValue);
        // An answer without canBeRebased or mergeStateStatus reads as "GitHub can rebase it" and not behind.
        Assert.True(facts.CanBeRebased);
        Assert.False(facts.Behind);
    }

    // Deskbar task cf33474c: the two flags that say GitHub's "Rebase and merge" cannot land a mergeable pull request.
    [Fact]
    public void ParsesCanBeRebasedAndBehind()
    {
        const string json = """
            {"data":{"repository":{"p12":{"state":"OPEN","mergeable":"MERGEABLE","canBeRebased":false,"mergeStateStatus":"BEHIND",
            "baseRefName":"main","baseRef":{"target":{"oid":"abc"}},"mergeCommit":null},
            "p13":{"state":"OPEN","mergeable":"MERGEABLE","canBeRebased":true,"mergeStateStatus":"CLEAN",
            "baseRefName":"main","baseRef":{"target":{"oid":"abc"}},"mergeCommit":null}}}}
            """;

        var facts = RepoWatch.ParseRepository([Pr12, Pr13], json).Value;

        Assert.False(facts[0].CanBeRebased);
        Assert.True(facts[0].Behind);
        Assert.True(facts[1].CanBeRebased);
        Assert.False(facts[1].Behind);
    }

    // Deskbar-reports #59, #61, #71: the repository's rebaseMergeAllowed goes on every fact, viewerDidAuthor per pull
    // request; only an explicit false counts, so an answer without them keeps the old reading.
    [Fact]
    public void ParsesRebaseMergeAllowedAndViewerDidAuthor()
    {
        const string json = """
            {"data":{"repository":{"rebaseMergeAllowed":false,
            "p12":{"state":"OPEN","mergeable":"MERGEABLE","canBeRebased":false,"viewerDidAuthor":false,
            "baseRefName":"main","baseRef":{"target":{"oid":"abc"}},"mergeCommit":null},
            "p13":{"state":"OPEN","mergeable":"MERGEABLE",
            "baseRefName":"main","baseRef":{"target":{"oid":"abc"}},"mergeCommit":null}}}}
            """;

        var facts = RepoWatch.ParseRepository([Pr12, Pr13], json).Value;

        Assert.All(facts, f => Assert.False(f.RebaseMergeAllowed));
        Assert.False(facts[0].ViewerDidAuthor);
        Assert.True(facts[1].ViewerDidAuthor);
    }

    // Deskbar task ec45a034: with about 55 pull requests in flight in one repository the single query passed Windows'
    // 32,767-character command line, gh could not start, and the whole repository went unwatched. Batches keep every
    // query far under that, in order, with nothing lost or repeated.
    [Fact]
    public void ManyPullRequestsAreAskedInBatchesThatFitOnACommandLine()
    {
        var links = Enumerable.Range(1000, 107).Select(n => new PullRequestLink("AppifySheets", "personalized-health", n)).ToArray();

        var batches = RepoWatch.Batches(links);

        Assert.Equal(6, batches.Count);
        Assert.All(batches, b => Assert.InRange(b.Count, 1, RepoWatch.BatchSize));
        Assert.Equal(links, batches.SelectMany(b => b));
        Assert.All(batches, b => Assert.True(RepoWatch.Query(b).Length < 16_000, $"{RepoWatch.Query(b).Length} characters"));
        // The single query the watch used to send would not fit at all.
        Assert.True(RepoWatch.Query(links).Length > 32_767);
    }

    [Fact]
    public void NoLinksMakeNoBatches() => Assert.Empty(RepoWatch.Batches([]));

    [Fact]
    public void QueryAsksForRebaseMergeAllowedAndViewerDidAuthor()
    {
        var query = RepoWatch.Query([Pr12]);
        Assert.Contains("rebaseMergeAllowed", query);
        Assert.Contains("viewerDidAuthor", query);
    }

    // Deskbar-reports #150: a pull request sits on its base's tip when its first commit's only parent is the base's head.
    // Another parent, a second parent (a merge) or a missing base all read as not on the tip, the old reading.
    [Fact]
    public void ParsesSitsOnBaseHead()
    {
        const string json = """
            {"data":{"repository":{
            "p12":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","baseRef":{"target":{"oid":"abc"}},"mergeCommit":null,
              "firstCommit":{"nodes":[{"commit":{"parents":{"totalCount":1,"nodes":[{"oid":"abc"}]}}}]}},
            "p13":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","baseRef":{"target":{"oid":"abc"}},"mergeCommit":null,
              "firstCommit":{"nodes":[{"commit":{"parents":{"totalCount":1,"nodes":[{"oid":"old"}]}}}]}},
            "p14":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","baseRef":{"target":{"oid":"abc"}},"mergeCommit":null,
              "firstCommit":{"nodes":[{"commit":{"parents":{"totalCount":2,"nodes":[{"oid":"abc"},{"oid":"other"}]}}}]}},
            "p15":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","baseRef":null,"mergeCommit":null,
              "firstCommit":{"nodes":[{"commit":{"parents":{"totalCount":1,"nodes":[{"oid":"abc"}]}}}]}}}}}
            """;
        PullRequestLink[] links = [Pr12, Pr13, new("AppifySheets", "Deskbar", 14), new("AppifySheets", "Deskbar", 15)];

        var facts = RepoWatch.ParseRepository(links, json).Value;

        Assert.Equal([true, false, false, false], facts.Select(f => f.SitsOnBaseHead));
    }

    [Fact]
    public void QueryAsksForTheFirstCommitsParents() =>
        Assert.Contains("baseRef { target { oid } } firstCommit: commits(first: 1) { nodes { commit { parents(first: 2) { totalCount nodes { oid } } } } }", RepoWatch.Query([Pr12]));

    [Fact]
    public void QueryAsksForCanBeRebasedAndMergeStateStatus() =>
        Assert.Contains("canBeRebased mergeStateStatus", RepoWatch.Query([Pr12]));

    [Fact]
    public void ParsesMergedWithMergeCommit()
    {
        const string json = """
            {"data":{"repository":{"p12":{"state":"MERGED","mergeable":"UNKNOWN","baseRefName":"main",
            "baseRef":{"target":{"oid":"abc"}},"mergeCommit":{"oid":"def456"}}}}}
            """;

        var facts = RepoWatch.ParseRepository([Pr12], json).Value.Single();

        Assert.Equal(PullRequestState.Merged, facts.State);
        Assert.Equal(Mergeable.Unknown, facts.Mergeable);
        Assert.Equal("def456", facts.MergeCommit.Value);
    }

    [Fact]
    public void MissingAliasFails()
    {
        const string json = """
            {"data":{"repository":{"p12":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main",
            "baseRef":{"target":{"oid":"abc"}},"mergeCommit":null}}}}
            """;

        Assert.True(RepoWatch.ParseRepository([Pr12, Pr13], json).IsFailure);
    }

    [Fact]
    public void ParsesRunsFinishedAndRunning()
    {
        const string json = """
            [{"name":"Release","status":"completed","conclusion":"success","url":"https://x/1"},
             {"name":"Deploy","status":"in_progress","conclusion":null,"url":"https://x/2"}]
            """;

        var runs = RepoWatch.ParseRuns(json).Value;

        Assert.Equal(new RunFacts("Release", "https://x/1", true, "success"), runs[0]);
        Assert.Equal(new RunFacts("Deploy", "https://x/2", false, ""), runs[1]);
    }

    // The start time and event a cancelled run's successor is found by (Deskbar task 08bafb3c), in gh's own shape.
    [Fact]
    public void ParsesRunsStartTimeAndEvent()
    {
        const string json = """
            [{"conclusion":"cancelled","createdAt":"2026-11-29T11:21:13Z","event":"push","name":"Release","status":"completed","url":"https://x/1"}]
            """;

        var run = Assert.Single(RepoWatch.ParseRuns(json).Value);

        Assert.Equal(new DateTimeOffset(2026, 11, 29, 11, 21, 13, TimeSpan.Zero), run.CreatedAt);
        Assert.Equal("push", run.Event);
        Assert.Equal("cancelled", run.Conclusion);
    }

    // Captured from the real gh on 2026-11-27 (Deskbar pull request 646 open, 665 merged; the merge commit's runs), the
    // shapes the rules were written against: an open one has mergeCommit null, a merged one mergeable UNKNOWN.
    [Fact]
    public void ParsesTheRealGhAnswers()
    {
        var link646 = new PullRequestLink("AppifySheets", "Deskbar", 646);
        var link665 = new PullRequestLink("AppifySheets", "Deskbar", 665);
        const string repository = """
            {"data":{"repository":{"p646":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","baseRef":{"target":{"oid":"bc5072b3a049e56e01da198e86c74123ada18cc6"}},"mergeCommit":null},"p665":{"state":"MERGED","mergeable":"UNKNOWN","baseRefName":"main","baseRef":{"target":{"oid":"bc5072b3a049e56e01da198e86c74123ada18cc6"}},"mergeCommit":{"oid":"bc5072b3a049e56e01da198e86c74123ada18cc6"}}}}}
            """;
        const string runs = """
            [{"conclusion":"success","name":"Store submission","status":"completed","url":"https://github.com/AppifySheets/Deskbar/actions/runs/45978464409"},{"conclusion":"success","name":"Release","status":"completed","url":"https://github.com/AppifySheets/Deskbar/actions/runs/45977664277"}]
            """;

        var facts = RepoWatch.ParseRepository([link646, link665], repository).Value;

        Assert.Equal(new PullFacts(link646, PullRequestState.Open, Mergeable.Mergeable, "main", "bc5072b3a049e56e01da198e86c74123ada18cc6", Maybe<string>.None), facts[0]);
        Assert.Equal(PullRequestState.Merged, facts[1].State);
        Assert.Equal("bc5072b3a049e56e01da198e86c74123ada18cc6", facts[1].MergeCommit.Value);
        Assert.All(RepoWatch.ParseRuns(runs).Value, run => Assert.True(run.Finished && run.Conclusion == "success"));
    }

    [Fact]
    public void QueryNamesEveryPullRequest()
    {
        var query = RepoWatch.Query([Pr12, Pr13]);

        Assert.Contains("p12: pullRequest(number: 12)", query);
        Assert.Contains("p13: pullRequest(number: 13)", query);
        Assert.Contains("repository(owner: \"AppifySheets\", name: \"Deskbar\")", query);
    }

    // Deskbar task e741a4e0: the head commit and its check rollup, folded into HeadChecks.
    [Theory]
    [InlineData("{\"state\":\"SUCCESS\"}", HeadChecks.Success)]
    [InlineData("{\"state\":\"FAILURE\"}", HeadChecks.Failure)]
    [InlineData("{\"state\":\"ERROR\"}", HeadChecks.Failure)]
    [InlineData("{\"state\":\"PENDING\"}", HeadChecks.Pending)]
    [InlineData("{\"state\":\"EXPECTED\"}", HeadChecks.Pending)]
    [InlineData("{\"state\":\"SOMETHING_NEW\"}", HeadChecks.Pending)]
    [InlineData("null", HeadChecks.None)]
    public void ParsesTheHeadCommitsChecks(string rollup, HeadChecks expected)
    {
        var json = """
            {"data":{"repository":{"p12":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main",
            "baseRef":{"target":{"oid":"abc"}},"mergeCommit":null,
            "commits":{"nodes":[{"commit":{"oid":"head1","statusCheckRollup":ROLLUP}}]}}}}}
            """.Replace("ROLLUP", rollup);

        var facts = RepoWatch.ParseRepository([Pr12], json).Value.Single();

        Assert.Equal("head1", facts.HeadCommit);
        Assert.Equal(expected, facts.Checks);
    }

    // An answer without the commits field (the shape before task e741a4e0) still parses: no head, no checks.
    [Fact]
    public void ParsesAnAnswerWithoutCommits()
    {
        const string json = """
            {"data":{"repository":{"p12":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main",
            "baseRef":{"target":{"oid":"abc"}},"mergeCommit":null}}}}
            """;

        var facts = RepoWatch.ParseRepository([Pr12], json).Value.Single();

        Assert.Equal("", facts.HeadCommit);
        Assert.Equal(HeadChecks.None, facts.Checks);
    }

    [Fact]
    public void QueryAsksForTheHeadCommitsChecks() =>
        Assert.Contains("commits(last: 1) { nodes { commit { oid statusCheckRollup { state } } } }", RepoWatch.Query([Pr12]));
}
