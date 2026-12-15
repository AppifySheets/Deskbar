using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// A STACKED PULL REQUEST RUNS WHEN ITS CARRIER RUNS (Deskbar task c8383208; the rule is in StackedMerges' header). The
// JSON below is what GitHub answered on 2026-12-16 for personalized-health #1065, merged into feat/insurance-requests, and
// for #1063, which took that branch to main.
public sealed class StackedMergesTests
{
    static readonly PullRequestLink Stacked = new("AppifySheets", "personalized-health", 1065);
    static readonly DateTimeOffset StackedMerge = new(2026, 12, 13, 7, 41, 0, TimeSpan.Zero);

    [Fact]
    public void A_pull_request_merged_into_a_feature_branch_names_that_branch()
    {
        var json = """{"state":"MERGED","closedAt":"2026-12-13T07:41:00Z","mergeCommit":{"oid":"3899be8"},"body":"","base":"feat/insurance-requests","defaultBranch":"main"}""";

        Assert.Equal(Maybe.From("feat/insurance-requests"), StackedMerges.StackedOn(json));
        // The added fields do not disturb what ParseMerge reads.
        Assert.Equal(PullRequestState.Merged, RunningChanges.ParseMerge(json).Value.State);
    }

    [Theory]
    [InlineData("""{"state":"MERGED","base":"main","defaultBranch":"main"}""")]
    [InlineData("""{"state":"MERGED"}""")]
    [InlineData("""{"state":"MERGED","base":"feat/x"}""")]
    [InlineData("not json")]
    public void One_merged_into_the_default_branch_or_an_answer_without_both_is_not_stacked(string json) =>
        Assert.True(StackedMerges.StackedOn(json).HasNoValue);

    [Fact]
    public void The_carriers_path_asks_for_closed_pull_requests_with_the_branch_as_head() =>
        Assert.Equal("repos/AppifySheets/personalized-health/pulls?state=closed&head=AppifySheets:feat/insurance-requests&per_page=30",
            StackedMerges.CarriersPath(Stacked, "feat/insurance-requests"));

    [Fact]
    public void The_measured_carrier_list_is_read()
    {
        var carriers = StackedMerges.ParseCarriers(
            """[{"base":"main","defaultBranch":"main","mergeCommit":"45bc249129c91ed77a337f0b479c45f52638441b","mergedAt":"2026-12-13T08:24:36Z","number":1063}]""");

        var carrier = Assert.Single(carriers.Value);
        Assert.Equal(new Carrier(1063, new DateTimeOffset(2026, 12, 13, 8, 24, 36, TimeSpan.Zero),
            "45bc249129c91ed77a337f0b479c45f52638441b", "main", "main"), carrier);
        Assert.False(carrier.Stacked);
    }

    [Theory]
    [InlineData("""{"number":1}""")]
    [InlineData("""[{"number":1063,"mergedAt":"2026-12-13T08:24:36Z","base":"main","defaultBranch":"main"}]""")]
    [InlineData("nope")]
    public void A_carrier_list_that_is_not_as_measured_is_a_failure(string json) =>
        Assert.True(StackedMerges.ParseCarriers(json).IsFailure);

    [Fact]
    public void An_empty_list_means_the_branch_has_not_been_merged_on_yet() =>
        Assert.Empty(StackedMerges.CarriersOf(StackedMerges.ParseCarriers("[]").Value, StackedMerge));

    // A branch can be merged on more than once (into staging, then into main); every candidate merged at or after the
    // stacked one is tried, earliest first, and an earlier one, which cannot hold it, never is.
    [Fact]
    public void The_candidates_are_those_merged_at_or_after_the_stacked_one_earliest_first()
    {
        var before = new Carrier(1, StackedMerge.AddHours(-1), "aaaaaaa", "main", "main");
        var staging = new Carrier(2, StackedMerge.AddHours(1), "bbbbbbb", "staging", "main");
        var main = new Carrier(3, StackedMerge.AddHours(5), "ccccccc", "main", "main");

        Assert.Equal([staging, main], StackedMerges.CarriersOf([main, before, staging], StackedMerge));
        Assert.Empty(StackedMerges.CarriersOf([before], StackedMerge));
        // With no merge time known, all of them.
        Assert.Equal([before, staging, main], StackedMerges.CarriersOf([main, before, staging], Maybe<DateTimeOffset>.None));
    }

    [Fact]
    public void A_carrier_merged_into_another_feature_branch_is_stacked_in_turn() =>
        Assert.True(new Carrier(4, StackedMerge, "ddddddd", "feat/outer", "main").Stacked);
}
