using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The machine-busy hold's state (MachineLoad, task c454d19a), fed fake readings a second apart: busy only when the
// average over the whole window is over a threshold, and over only when it falls under the lower one.
public sealed class MachineLoadTests
{
    static readonly DateTimeOffset T0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    static readonly BusySettings Settings = new(true, MachineLoad.DefaultCpu, MachineLoad.DefaultMemory, MachineLoad.DefaultMinutes);

    // `seconds` samples a second apart from `start`, each with the given load, fed through Next.
    static MachineLoadState Feed(MachineLoadState state, int seconds, double cpu, double memory = 40, int start = 0,
        BusySettings? settings = null) =>
        Enumerable.Range(start, seconds)
            .Aggregate(state, (s, i) => MachineLoad.Next(s, new LoadSample(T0.AddSeconds(i), cpu, memory), settings ?? Settings));

    [Fact]
    public void A_saturated_CPU_for_the_whole_window_is_busy()
    {
        var state = Feed(MachineLoadState.Empty, 120, cpu: 95);

        Assert.True(state.Busy);
        Assert.Equal("the CPU averaged 95% over the last 2 minutes", state.Why);
        Assert.Equal("the machine is busy: the CPU averaged 95% over the last 2 minutes", MachineLoad.Hold(state).Value);
    }

    // What was measured on this PC: single seconds past 100%, 15-second averages up to 47%. A burst is not a spell.
    [Fact]
    public void A_burst_of_a_few_seconds_is_not_busy()
    {
        var calm = Feed(MachineLoadState.Empty, 100, cpu: 15);
        var state = Feed(calm, 20, cpu: 100, start: 100);

        Assert.False(state.Busy);
    }

    [Fact]
    public void Less_than_a_window_of_samples_decides_nothing()
    {
        var state = Feed(MachineLoadState.Empty, 60, cpu: 100);

        Assert.False(state.Busy);
    }

    [Fact]
    public void Memory_in_use_is_a_second_signal()
    {
        var state = Feed(MachineLoadState.Empty, 120, cpu: 20, memory: 93);

        Assert.True(state.Busy);
        Assert.Equal("memory in use averaged 93% over the last 2 minutes", state.Why);
    }

    // The hysteresis: once busy at 80, an average of 70 keeps it busy; only under 60 ends it.
    [Fact]
    public void It_stays_busy_until_the_average_falls_under_the_lower_threshold()
    {
        var busy = Feed(MachineLoadState.Empty, 120, cpu: 90);
        var stillBusy = Feed(busy, 120, cpu: 70, start: 120);
        var over = Feed(stillBusy, 120, cpu: 40, start: 240);

        Assert.True(stillBusy.Busy);
        Assert.Equal(busy.BusySince, stillBusy.BusySince);
        Assert.Equal("the CPU averaged 70% over the last 2 minutes", stillBusy.Why);
        Assert.False(over.Busy);
    }

    [Fact]
    public void Memory_must_fall_under_its_own_lower_threshold_too()
    {
        var busy = Feed(MachineLoadState.Empty, 120, cpu: 20, memory: 92);
        var stillBusy = Feed(busy, 120, cpu: 20, memory: 87, start: 120);
        var over = Feed(stillBusy, 120, cpu: 20, memory: 80, start: 240);

        Assert.True(stillBusy.Busy);
        Assert.False(over.Busy);
    }

    // After the PC slept, the samples before the gap drop out and nothing is decided until a whole window is seen again.
    [Fact]
    public void A_gap_in_the_samples_decides_nothing_until_a_window_is_seen_again()
    {
        var busy = Feed(MachineLoadState.Empty, 120, cpu: 95);
        var afterSleep = Feed(busy, 30, cpu: 10, start: 3600);

        Assert.True(afterSleep.Busy);
        Assert.Equal(30, afterSleep.Samples.Count());
    }

    [Fact]
    public void Turned_off_it_is_never_busy()
    {
        var off = Settings with { On = false };
        var state = Feed(MachineLoadState.Empty, 120, cpu: 100, settings: off);

        Assert.False(state.Busy);
        Assert.True(MachineLoad.Hold(state).HasNoValue);
    }

    [Fact]
    public void The_window_and_thresholds_are_the_settings()
    {
        var settings = new BusySettings(true, Cpu: 50, Memory: 95, Minutes: 1);
        var state = Feed(MachineLoadState.Empty, 60, cpu: 55, settings: settings);

        Assert.True(state.Busy);
        Assert.Equal("the CPU averaged 55% over the last minute", state.Why);
        Assert.Equal(30, settings.CpuRelease);
    }

    // Deskbar task d2952322: a restart mid-spell read as calm at once, and carry-ons went into a busy CPU. Until a whole
    // window has been seen, "not busy" is only the empty start, and Measuring says so.
    [Fact]
    public void It_is_measuring_until_a_whole_window_has_been_seen()
    {
        var early = Feed(MachineLoadState.Empty, 60, cpu: 90);
        var full = Feed(early, 60, cpu: 90, start: 60);

        Assert.True(early.Measuring(T0.AddSeconds(60), Settings.Window));
        Assert.False(early.Measured);
        Assert.False(full.Measuring(T0.AddSeconds(120), Settings.Window));
        Assert.True(full.Measured);
    }

    // No readings at all (compatibility mode reads no load) is not measuring: nothing may wait on a window never coming.
    [Fact]
    public void Without_readings_it_is_not_measuring() =>
        Assert.False(MachineLoadState.Empty.Measuring(T0, Settings.Window));

    // Readings that stop before the first window fills (the counters failed) must not hold the carry-ons for good.
    [Fact]
    public void Readings_silent_for_a_window_are_no_longer_measuring()
    {
        var early = Feed(MachineLoadState.Empty, 30, cpu: 90);

        Assert.True(early.Measuring(T0.AddSeconds(100), Settings.Window));
        Assert.False(early.Measuring(T0.AddSeconds(29) + Settings.Window, Settings.Window));
    }

    // A gap after sleep leaves fewer samples than a window, but the load was measured before it: not measuring again.
    [Fact]
    public void A_gap_after_sleep_keeps_it_measured()
    {
        var calm = Feed(MachineLoadState.Empty, 120, cpu: 10);
        var afterSleep = Feed(calm, 30, cpu: 10, start: 3600);

        Assert.True(afterSleep.Measured);
        Assert.False(afterSleep.Measuring(T0.AddSeconds(3630), Settings.Window));
    }

    // With the hold off the load is still measured, so turning it off cannot keep carry-ons waiting for good.
    [Fact]
    public void Turned_off_it_is_still_measured()
    {
        var state = Feed(MachineLoadState.Empty, 120, cpu: 10, settings: Settings with { On = false });

        Assert.True(state.Measured);
    }

    // --- calm, for the climb out of a spell (Deskbar task b4030bec) ---------------------------------------------------

    // The spell is over and the last 20 seconds sit under both release thresholds: calm, so the pace may climb faster.
    [Fact]
    public void Low_load_over_the_last_seconds_after_a_spell_is_calm()
    {
        var after = Feed(Feed(MachineLoadState.Empty, 120, cpu: 90), 120, cpu: 30, start: 120);

        Assert.False(after.Busy);
        Assert.True(MachineLoad.Calm(after, Settings, T0.AddSeconds(239)));
    }

    // The two-minute average is under the release line, but a carry-on's build is loading the machine again right now:
    // not calm, so the climb is back to one a minute.
    [Fact]
    public void A_load_coming_back_in_the_last_seconds_is_not_calm()
    {
        var state = Feed(Feed(Feed(MachineLoadState.Empty, 120, cpu: 90), 100, cpu: 50, start: 120), 20, cpu: 70, start: 220);

        Assert.False(state.Busy);
        Assert.False(MachineLoad.Calm(state, Settings, T0.AddSeconds(239)));
    }

    // Memory over its release line is not calm, whatever the CPU says.
    [Fact]
    public void Memory_over_its_release_line_is_not_calm() =>
        Assert.False(MachineLoad.Calm(Feed(MachineLoadState.Empty, 120, cpu: 10, memory: 87), Settings, T0.AddSeconds(119)));

    // Busy, turned off, readings gone quiet, or too few of them: never calm, so nothing is sped up on a guess.
    [Fact]
    public void Busy_off_stale_or_unmeasured_is_never_calm()
    {
        var calm = Feed(MachineLoadState.Empty, 120, cpu: 10);

        Assert.True(MachineLoad.Calm(calm, Settings, T0.AddSeconds(119)));
        Assert.False(MachineLoad.Calm(Feed(MachineLoadState.Empty, 120, cpu: 95), Settings, T0.AddSeconds(119)));
        Assert.False(MachineLoad.Calm(calm, Settings with { On = false }, T0.AddSeconds(119)));
        Assert.False(MachineLoad.Calm(calm, Settings, T0.AddSeconds(130)));
        Assert.False(MachineLoad.Calm(Feed(MachineLoadState.Empty, 5, cpu: 10), Settings, T0.AddSeconds(4)));
        Assert.False(MachineLoad.Calm(MachineLoadState.Empty, Settings, T0));
    }
}
