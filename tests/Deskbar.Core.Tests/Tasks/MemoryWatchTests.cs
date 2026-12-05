using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Spec section 1 (the memory trip): memory average only, once per spell, hold on or off.
public class MemoryWatchTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    // Defaults: memory 90, two minutes, release at 85.
    static BusySettings Settings(bool on = true) => new(on, 80, 90, 2);

    // Feeds one sample a second from second `from` up to and including `to`; counts the trips.
    static (MemoryWatchState State, int Trips) Feed(MemoryWatchState state, int from, int to, double cpu, double memory, BusySettings settings) =>
        Enumerable.Range(from, to - from + 1).Aggregate((State: state, Trips: 0), (acc, second) =>
        {
            var (next, tripped) = MemoryWatch.Next(acc.State, new LoadSample(T0.AddSeconds(second), cpu, memory), settings);
            return (next, acc.Trips + (tripped ? 1 : 0));
        });

    [Fact]
    public void Trips_once_when_the_average_reaches_the_threshold()
    {
        var first = Feed(MemoryWatchState.Empty, 0, 120, 10, 91, Settings());
        var more = Feed(first.State, 121, 180, 10, 91, Settings());

        Assert.Equal(1, first.Trips);
        Assert.Equal(0, more.Trips);
    }

    [Fact]
    public void Trips_with_the_hold_switched_off() =>
        Assert.Equal(1, Feed(MemoryWatchState.Empty, 0, 120, 10, 91, Settings(on: false)).Trips);

    [Fact]
    public void Releases_under_threshold_minus_gap_then_trips_again()
    {
        var a = Feed(MemoryWatchState.Empty, 0, 120, 10, 91, Settings());
        var b = Feed(a.State, 121, 300, 10, 84, Settings());
        var c = Feed(b.State, 301, 480, 10, 91, Settings());

        Assert.Equal(2, a.Trips + b.Trips + c.Trips);
    }

    [Fact]
    public void Does_not_trip_again_while_it_stays_above_the_release_level()
    {
        var a = Feed(MemoryWatchState.Empty, 0, 120, 10, 91, Settings());
        var b = Feed(a.State, 121, 300, 10, 87, Settings());
        var c = Feed(b.State, 301, 480, 10, 91, Settings());

        Assert.Equal(1, a.Trips + b.Trips + c.Trips);
    }

    [Fact]
    public void Cpu_alone_never_trips() =>
        Assert.Equal(0, Feed(MemoryWatchState.Empty, 0, 300, 99, 50, Settings()).Trips);

    [Fact]
    public void No_trip_before_the_window_is_full() =>
        Assert.Equal(0, Feed(MemoryWatchState.Empty, 0, 60, 10, 95, Settings()).Trips);
}
