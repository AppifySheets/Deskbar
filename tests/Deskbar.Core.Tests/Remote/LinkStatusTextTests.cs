using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// The one line Manage shows for the link; the copy is fixed, so every row of the table is pinned here.
public class LinkStatusTextTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    static readonly DateTimeOffset TenMinAgo = Now.AddMinutes(-10);

    [Theory]
    [InlineData(LinkState.Off, null, null, null, false, null, "Off")]
    [InlineData(LinkState.NotPaired, null, null, null, false, null, "Not paired with a server.")]
    [InlineData(LinkState.Listening, "100.64.0.1:47821", null, null, false, null, "Listening on 100.64.0.1:47821. No PC paired yet.")]
    [InlineData(LinkState.Listening, "100.64.0.1:47821", "LAPTOP", null, false, null, "Listening on 100.64.0.1:47821. LAPTOP has not connected yet.")]
    [InlineData(LinkState.Listening, "100.64.0.1:47821", "LAPTOP", null, true, null, "Listening on 100.64.0.1:47821. LAPTOP last seen 10 min ago.")]
    [InlineData(LinkState.Connecting, "100.64.0.1:47821", null, null, false, null, "Connecting to 100.64.0.1:47821…")]
    [InlineData(LinkState.Connecting, "100.64.0.1:47821", null, null, false, "timed out", "Connecting to 100.64.0.1:47821. Last try: timed out")]
    [InlineData(LinkState.Connected, null, "BIGBOX", "2.7.1", true, null, "Connected to BIGBOX, Deskbar 2.7.1. Last heard 10 min ago.")]
    [InlineData(LinkState.Refused, null, null, null, false, "versions differ", "Refused: versions differ")]
    [InlineData(LinkState.Problem, null, null, null, false, "Port 47821 is in use.", "Port 47821 is in use.")]
    public void Each_state_reads_as_specified(LinkState state, string? endpoint, string? machine, string? version, bool seen, string? problem, string expected) =>
        Assert.Equal(expected, LinkStatusText.Describe(new LinkStatus(state, endpoint, machine, version, seen ? TenMinAgo : null, problem), Now));

    [Theory]
    [InlineData(30, "just now")]
    [InlineData(600, "10 min ago")]
    [InlineData(7200, "2 h ago")]
    [InlineData(259200, "3 d ago")]
    public void Ago_reads_plainly(int seconds, string expected) =>
        Assert.Equal(expected, LinkStatusText.Ago(Now.AddSeconds(-seconds), Now));

    [Fact] public void A_time_in_the_future_reads_as_just_now() => Assert.Equal("just now", LinkStatusText.Ago(Now.AddMinutes(5), Now));

    [Fact]
    public void The_default_timings_are_the_agreed_ones() =>
        Assert.Equal(new LinkTimings(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(10)), LinkTimings.Default);
}
