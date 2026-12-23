using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar-reports #194: personalized-health's pull requests are held until their own "Tests passed" check is green.
public class RepoWatchTestsHoldTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);
    static readonly PullRequestLink Health = new("AppifySheets", "personalized-health", 12);
    static readonly PullRequestLink Other = new("AppifySheets", "Deskbar", 12);
    const string Ask = "Merge [PR 12](https://github.com/AppifySheets/personalized-health/pull/12): CI is green";

    static PullFacts Parsed(PullRequestLink link, string rollup, bool draft = false) =>
        RepoWatch.ParseRepository([link], """
            {"data":{"repository":{"p12":{"state":"OPEN","mergeable":"MERGEABLE","baseRefName":"main","isDraft":DRAFT,
            "baseRef":{"target":{"oid":"abc"}},"mergeCommit":null,
            "commits":{"nodes":[{"commit":{"oid":"head1","statusCheckRollup":ROLLUP}}]}}}}}
            """.Replace("ROLLUP", rollup).Replace("DRAFT", draft ? "true" : "false")).Value.Single();

    static string Run(string status, string conclusion, string started = "2026-12-23T04:00:00Z", string name = "Tests passed") =>
        JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["__typename"] = "CheckRun", ["name"] = name, ["status"] = status,
            ["conclusion"] = conclusion.Length > 0 ? conclusion : null, ["startedAt"] = started.Length > 0 ? started : null,
        });

    static string Rollup(params string[] runs) => "{\"state\":\"PENDING\",\"contexts\":{\"nodes\":[" + string.Join(",", runs) + "]}}";

    // The watch's memory after one real poll of a task's pull request.
    static RepoWatchState Polled(PullFacts facts)
    {
        var made = TaskBoard.Empty.Create("t", Maybe<Guid>.None, new TaskSession("s1", @"C:\x", Now, Maybe<DateTimeOffset>.None), Now, Guid.NewGuid()).Value;
        var board = made.Board.AddPullRequest(made.Task.Id, facts.Link, Now).Value;
        return RepoWatch.Poll(RepoWatchState.Empty, board, facts.Link.Repository, [facts], Now).State;
    }

    [Fact]
    public void Only_the_guarded_repository_is_asked_for_the_named_check()
    {
        Assert.Contains("contexts(first: 100)", RepoWatch.Query([Health]));
        Assert.Contains("statusCheckRollup { state } } } }", RepoWatch.Query([Other]));
    }

    [Fact]
    public void The_named_check_is_read_from_the_head_commit()
    {
        Assert.Equal(OwnTests.Passed, Parsed(Health, Rollup(Run("COMPLETED", "SUCCESS"), Run("COMPLETED", "FAILURE", name: "Lint"))).Tests);
        Assert.Equal(OwnTests.Failed, Parsed(Health, Rollup(Run("COMPLETED", "FAILURE"))).Tests);
        Assert.Equal(OwnTests.Running, Parsed(Health, Rollup(Run("QUEUED", "", ""))).Tests);
        Assert.Equal(OwnTests.NeverRan, Parsed(Health, Rollup(Run("COMPLETED", "SUCCESS", name: "Lint"))).Tests);
        Assert.Equal(OwnTests.NeverRan, Parsed(Health, Rollup(Run("COMPLETED", "CANCELLED"))).Tests);
        Assert.Equal(OwnTests.NeverRan, Parsed(Health, "null").Tests);
        Assert.Equal(OwnTests.NotRead, Parsed(Other, Rollup(Run("COMPLETED", "FAILURE"))).Tests);
    }

    // The same check twice on one head: the latest start decides, and a queued one is later than any.
    [Fact]
    public void The_latest_run_of_the_check_decides()
    {
        var red = Run("COMPLETED", "FAILURE", "2026-12-23T04:00:00Z");
        Assert.Equal(OwnTests.Passed, Parsed(Health, Rollup(Run("COMPLETED", "SUCCESS", "2026-12-23T05:00:00Z"), red)).Tests);
        Assert.Equal(OwnTests.Running, Parsed(Health, Rollup(red, Run("QUEUED", "", ""))).Tests);
    }

    [Fact]
    public void A_pull_request_is_held_unless_its_check_was_just_seen_green()
    {
        string Why(PullFacts facts) => RepoWatch.HeldByTests(Health, Polled(facts), Now).GetValueOrDefault("");
        var green = Polled(Parsed(Health, Rollup(Run("COMPLETED", "SUCCESS"))));

        Assert.Equal("", RepoWatch.HeldByTests(Health, green, Now).GetValueOrDefault(""));
        Assert.Equal("head1", RepoWatch.GreenHead(Health, green).GetValueOrDefault(""));
        Assert.Contains("is red", Why(Parsed(Health, Rollup(Run("COMPLETED", "FAILURE")))));
        Assert.Contains("still running", Why(Parsed(Health, Rollup(Run("IN_PROGRESS", "")))));
        Assert.Contains("never ran", Why(Parsed(Health, "null")));
        Assert.Contains("draft", Why(Parsed(Health, Rollup(Run("COMPLETED", "SUCCESS")), draft: true)));
        // Never read, or read too long ago: held, and said as that.
        Assert.Contains("has not read", RepoWatch.HeldByTests(Health, RepoWatchState.Empty, Now).Value);
        Assert.Contains("has not read", RepoWatch.HeldByTests(Health, green, Now.AddMinutes(6)).Value);
    }

    // The earlier decision stands elsewhere: a red check holds nothing.
    [Fact]
    public void Another_repositorys_red_check_holds_nothing()
    {
        var red = Polled(Parsed(Other, Rollup(Run("COMPLETED", "FAILURE")), draft: true));

        Assert.True(RepoWatch.HeldByTests(Other, red, Now).HasNoValue);
        Assert.True(RepoWatch.GreenHead(Other, red).HasNoValue);
        Assert.True(RepoWatch.AskHeldByTests(Ask.Replace("personalized-health", "Deskbar"), red, Now, [Health]).HasNoValue);
    }

    // A merge ask is refused on a check known not to be green, and only then: not read never keeps a session from asking.
    [Fact]
    public void A_merge_ask_is_refused_only_on_a_check_known_not_to_be_green()
    {
        var red = Polled(Parsed(Health, Rollup(Run("COMPLETED", "FAILURE"))));

        Assert.Contains("\"Tests passed\" check is red", RepoWatch.AskHeldByTests(Ask, red, Now, [Health]).Value);
        // Only a task that records the pull request is woken when its checks finish.
        Assert.Contains("end your turn", RepoWatch.AskHeldByTests(Ask, red, Now, [Health]).Value);
        Assert.DoesNotContain("end your turn", RepoWatch.AskHeldByTests(Ask, red, Now, []).Value);
        Assert.True(RepoWatch.AskHeldByTests(Ask.Replace(": CI is green", ", or wait?"), red, Now, [Health]).HasNoValue);
        Assert.True(RepoWatch.AskHeldByTests(Ask, RepoWatchState.Empty, Now, [Health]).HasNoValue);
        Assert.True(RepoWatch.AskHeldByTests(Ask, Polled(Parsed(Health, Rollup(Run("COMPLETED", "SUCCESS")))), Now, [Health]).HasNoValue);
    }
}
