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

    static Func<BackgroundJob, Maybe<DateTimeOffset>> Wrote(DateTimeOffset? at) =>
        _ => at is { } written ? Maybe.From(written) : Maybe<DateTimeOffset>.None;

    [Fact]
    public void An_agent_launched_and_not_reported_is_out() =>
        Assert.True(BackgroundWork.Of([Job("agent1", BackgroundKind.Agent, t0)], Wrote(t0.AddMinutes(12)), t0.AddMinutes(13)).AgentsOut);

    // Deskbar task b67fb992: a Workflow run's agents call the model until it reports, its silences included.
    [Fact]
    public void A_workflow_run_not_reported_is_out_until_it_goes_stale()
    {
        var jobs = new[] { Job("w1", BackgroundKind.Workflow, t0) with { Run = "wf_1" } };

        Assert.True(BackgroundWork.Of(jobs, Wrote(t0.AddMinutes(1)), t0.AddMinutes(5)).AgentsOut);
        Assert.False(BackgroundWork.Of(jobs, Wrote(t0), t0 + BackgroundWork.StaleAfter).AgentsOut);
        Assert.Null(BackgroundWork.Of(jobs, Wrote(t0), t0).WaitWords);
    }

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

    // The second sign: a subagent's file written after the session's turn ended, within WroteWithin, counts as work
    // (a subagent that carried on by itself after an interim report; the parent's transcript says nothing).
    [Fact]
    public void A_write_after_the_turn_ended_and_within_the_window_counts()
    {
        var ended = Maybe.From(t0);
        Assert.True(BackgroundWork.WroteSinceTurnEnded([t0.AddMinutes(1)], ended, t0.AddMinutes(1) + BackgroundWork.WroteWithin));
        Assert.True(BackgroundWork.WroteSinceTurnEnded([t0.AddMinutes(-5), t0.AddSeconds(30)], ended, t0.AddSeconds(40)));
    }

    // A write before the turn's end is the work the turn already knew of: a real finish starts a turn that ends after it.
    [Fact]
    public void A_write_before_the_turn_ended_does_not_count()
    {
        Assert.False(BackgroundWork.WroteSinceTurnEnded([t0.AddSeconds(-1), t0], Maybe.From(t0), t0.AddSeconds(10)));
        Assert.False(BackgroundWork.WroteSinceTurnEnded([], Maybe.From(t0), t0.AddSeconds(10)));
    }

    [Fact]
    public void A_write_older_than_the_window_does_not_count()
    {
        var wrote = t0.AddMinutes(1);
        Assert.False(BackgroundWork.WroteSinceTurnEnded([wrote], Maybe.From(t0), wrote + BackgroundWork.WroteWithin + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void An_unknown_turn_end_never_counts() =>
        Assert.False(BackgroundWork.WroteSinceTurnEnded([t0], Maybe<DateTimeOffset>.None, t0));

    // The jobs an "I wait on my own job" is about (Deskbar task 94286255): commands and Monitors still inside their timeout.
    [Fact]
    public void Wait_jobs_are_the_commands_and_the_monitors_still_running()
    {
        var jobs = new[]
        {
            Job("agent1", BackgroundKind.Agent, t0), Job("bash1", BackgroundKind.Command, t0),
            Job("watch", BackgroundKind.Monitor, t0), Job("expired", BackgroundKind.Monitor, t0) with { Until = t0.AddMinutes(10) },
        };

        Assert.Equal(["bash1", "watch"], BackgroundWork.Of(jobs, Wrote(t0), t0.AddMinutes(10)).WaitJobs.Order());
        Assert.Empty(SessionBackground.None.WaitJobs);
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
