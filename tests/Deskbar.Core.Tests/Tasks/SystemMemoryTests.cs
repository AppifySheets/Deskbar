using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar-reports #206: the snapshot for a stopped command has to say what memory was at the stop, and by what measure.
public sealed class SystemMemoryTests
{
    const long Gib = 1024L * 1024 * 1024;
    static readonly DateTimeOffset Stopped = new(2026, 12, 25, 10, 50, 0, TimeSpan.Zero);
    static readonly DateTimeOffset At = Stopped.AddMinutes(4);

    static MemoryReading Reading(long available = 32) => new(128 * Gib, available * Gib, 96 * Gib, 160 * Gib, 12L * 1024 * 1024);

    static LowMemorySignal Signal(double secondsFromStop, long available = 32) => new(Stopped.AddSeconds(secondsFromStop), Reading(available));

    static MemorySnapshot Snapshot(MemoryState state) =>
        MemorySnapshots.Build([new(1, "python", 0, 2 * Gib, null, false)], _ => Maybe<string>.None, new TaskBoard([]), 75, 128, 73, At,
            _ => Result.Success(), state: state);

    static MemoryState State(DateTimeOffset? stoppedAt, params LowMemorySignal[] signals) => new(Reading(40), new LowMemoryLog(At.AddHours(-3), signals), stoppedAt);

    [Fact]
    public void The_snapshot_tells_available_memory_the_free_list_and_the_commit_charge()
    {
        var text = Snapshot(State(null)).Markdown(TimeZoneInfo.Utc);

        Assert.Contains("75% in use of 128.0 GB, two-minute average 73%", text);
        Assert.Contains("Now: 40.0 GB available, free page list 12 MB, commit charge 96.0 GB of 160.0 GB (60%).", text);
        Assert.Contains("low-memory signals in the last hour: none.", text);
        Assert.DoesNotContain("told of the stop", text);
    }

    [Fact]
    public void A_stop_is_told_with_the_reading_at_its_own_signal()
    {
        // One long before the stop, the stop's own, and one after it.
        var text = Snapshot(State(Stopped, Signal(-600, 1), Signal(-3, 33), Signal(1, 3), Signal(90, 2))).Markdown(TimeZoneInfo.Utc);

        Assert.Contains("told of the stop at 10:50:00. Windows gave its low-memory signal at 10:49:57; right after it: 33.0 GB available", text);
        Assert.Contains("signals in the last hour: 4, the latest at 10:51:30; right after it: 2.0 GB available", text);
    }

    [Fact]
    public void A_stop_without_a_signal_says_so()
    {
        var late = State(Stopped, Signal(-61, 7), Signal(3)).StopLine(At, TimeZoneInfo.Utc).Value;
        Assert.Contains("heard no low-memory signal", late);
        // The session may be told late, so the last signal before is named all the same.
        Assert.Contains("The last one before it was at 10:48:59; right after it: 7.0 GB available", late);
        Assert.Contains("was not listening", (MemoryState.Unknown with { StoppedAt = Stopped }).StopLine(At, TimeZoneInfo.Utc).Value);
    }

    // After a restart the trip of a session still waiting is raised again, for a stop this run could not have heard.
    [Fact]
    public void A_stop_the_log_does_not_reach_is_not_called_silent()
    {
        var restarted = new MemoryState(Reading(), new LowMemoryLog(Stopped.AddMinutes(2), []), Stopped);
        Assert.Contains("has no record", restarted.StopLine(At, TimeZoneInfo.Utc).Value);
        Assert.Contains("since Deskbar began listening at 10:52:00: none.", string.Join("\n", restarted.Lines(At, TimeZoneInfo.Utc)));
        Assert.Contains("has no record", State(Stopped).StopLine(Stopped.AddHours(2), TimeZoneInfo.Utc).Value);
    }

    [Fact]
    public void A_signal_just_after_the_stop_counts_when_none_came_before() =>
        Assert.Contains("signal at 10:50:01;", State(Stopped, Signal(1)).StopLine(At, TimeZoneInfo.Utc).Value);

    [Fact]
    public void An_unread_free_list_and_reading_are_unknown_and_not_zero()
    {
        Assert.Contains("free page list unknown", (Reading() with { FreeList = Maybe<long>.None }).Text());
        Assert.Contains("right after it: memory not readable",
            State(Stopped, new LowMemorySignal(Stopped, Maybe<MemoryReading>.None)).StopLine(At, TimeZoneInfo.Utc).Value);
    }

    [Fact]
    public void Signals_older_than_an_hour_are_dropped()
    {
        var kept = ImmutableQueue<LowMemorySignal>.Empty.With(Signal(0)).With(Signal(3000)).With(Signal(3601));
        Assert.Equal([Stopped.AddSeconds(3000), Stopped.AddSeconds(3601)], kept.Select(s => s.At));
    }

    [Fact]
    public void A_further_trip_on_a_stop_tells_the_reading_too()
    {
        var trip = new UsageTrip(At, MemoryInvestigations.ReapSignal, "a stop") { StoppedAt = Stopped };
        var line = MemoryInvestigator.FurtherTrip(trip, Snapshot(State(Stopped, Signal(-1))), TimeZoneInfo.Utc);

        Assert.Contains("Now: memory 75%, 40.0 GB available", line);
        Assert.Contains("low-memory signal at 10:49:59; right after it: 32.0 GB available", line);
    }
}
