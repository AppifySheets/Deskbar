using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// WHAT A WAITING SESSION STILL HAS RUNNING (Deskbar task a4094a85): a subagent out counts it working, within
// BackgroundWork.StaleAfter of its last sign of life; a command or a Monitor alone does not.
public sealed class BackgroundWorkTests
{
    static readonly DateTimeOffset t0 = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    static BackgroundJob Job(string id, BackgroundKind kind, DateTimeOffset? since = null) =>
        new(id, kind, "label", since is { } at ? Maybe.From(at) : Maybe<DateTimeOffset>.None);

    static Func<string, Maybe<DateTimeOffset>> Wrote(DateTimeOffset? at) =>
        _ => at is { } written ? Maybe.From(written) : Maybe<DateTimeOffset>.None;

    [Fact]
    public void An_agent_launched_and_not_reported_is_out() =>
        Assert.True(BackgroundWork.Of([Job("agent1", BackgroundKind.Agent, t0)], Wrote(t0.AddMinutes(12)), t0.AddMinutes(13)).AgentsOut);

    // Just launched or started again, no file of its own yet: its launch is its sign of life.
    [Fact]
    public void An_agent_with_no_file_yet_is_out_from_its_launch() =>
        Assert.True(BackgroundWork.Of([Job("agent1", BackgroundKind.Agent, t0)], Wrote(null), t0.AddSeconds(20)).AgentsOut);

    [Fact]
    public void A_monitor_or_command_alone_is_not_an_agent_out()
    {
        Assert.False(BackgroundWork.Of([Job("watch", BackgroundKind.Monitor, t0), Job("bash1", BackgroundKind.Command, t0)], Wrote(t0), t0.AddMinutes(1)).AgentsOut);
        Assert.False(BackgroundWork.Of([], Wrote(t0), t0).AgentsOut);
    }

    // Silent for StaleAfter, launch and file alike: hung or blocked, not counted. Just inside it: counted.
    [Fact]
    public void An_agent_silent_past_the_bound_is_not_out()
    {
        var jobs = new[] { Job("agent1", BackgroundKind.Agent, t0) };
        var wrote = Wrote(t0.AddMinutes(5));

        Assert.True(BackgroundWork.Of(jobs, wrote, t0.AddMinutes(5) + BackgroundWork.StaleAfter - TimeSpan.FromSeconds(1)).AgentsOut);
        Assert.False(BackgroundWork.Of(jobs, wrote, t0.AddMinutes(5) + BackgroundWork.StaleAfter).AgentsOut);
        Assert.False(BackgroundWork.Of([Job("agent1", BackgroundKind.Agent)], Wrote(null), t0).AgentsOut);
    }

    // The page's words for an idle session's wait: a command first, then a Monitor still inside its timeout, else none.
    [Fact]
    public void Wait_words_name_a_command_first_then_a_monitor_else_none()
    {
        var watch = Job("watch", BackgroundKind.Monitor, t0);
        var command = Job("bash1", BackgroundKind.Command, t0);

        Assert.Equal(BackgroundWork.CommandWords, BackgroundWork.Of([watch, command], Wrote(t0), t0).WaitWords);
        Assert.Equal(BackgroundWork.WatchWords, BackgroundWork.Of([watch], Wrote(t0), t0).WaitWords);
        Assert.Null(BackgroundWork.Of([watch with { Until = t0.AddMinutes(10) }], Wrote(t0), t0.AddMinutes(10)).WaitWords);
        Assert.Equal(BackgroundWork.WatchWords, BackgroundWork.Of([watch with { Until = t0.AddMinutes(10) }], Wrote(t0), t0.AddMinutes(9)).WaitWords);
        Assert.Null(BackgroundWork.Of([Job("agent1", BackgroundKind.Agent, t0)], Wrote(t0), t0).WaitWords);
        Assert.Equal("Command is running", BackgroundWork.CommandWords);
        Assert.Equal("Watching, wakes by itself", BackgroundWork.WatchWords);
    }
}
