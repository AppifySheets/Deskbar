using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// THE HOLD (section 3 of docs/superpowers/specs/2026-11-29-usage-watch-design.md; UsageHold's header): reload storm and
// early limit hold, the other four do not (fast burn stopped holding in Deskbar task 37051396); a signal still tripped
// keeps the hold going; it ends by itself 30 minutes after the last time a hold signal was seen tripped; a second signal
// adds its reason to the same hold.
public class UsageHoldTests
{
    static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test+4", TimeSpan.FromHours(4), "test+4", "test+4");
    static readonly DateTimeOffset T0 = new(2026, 11, 29, 10, 4, 0, TimeSpan.Zero);

    static UsageTrip Trip(UsageSignal signal, DateTimeOffset at, string summary = "21.7 points in 15 minutes") =>
        new(at, UsageAlarm.Name(signal), summary);

    static AlarmCheck Tripped(UsageSignal signal) => new(signal, 20, 15, "20 points");
    static AlarmCheck Clear(UsageSignal signal) => new(signal, 2, 15, "2 points");

    static readonly Maybe<UsageHold> None = Maybe<UsageHold>.None;

    [Theory]
    [InlineData(UsageSignal.FastBurn, false)]
    [InlineData(UsageSignal.ReloadStorm, true)]
    [InlineData(UsageSignal.EarlyLimit, true)]
    [InlineData(UsageSignal.Runaway, false)]
    [InlineData(UsageSignal.EmptyWakes, false)]
    [InlineData(UsageSignal.SpentElsewhere, false)]
    public void Only_the_two_hold_signals_hold(UsageSignal signal, bool holds)
    {
        var hold = UsageHold.Next(None, [Trip(signal, T0)], [Tripped(signal)], T0);

        Assert.Equal(holds, hold.HasValue);
    }

    // A trip made by hand for the investigator alone ("manual") never holds.
    [Fact]
    public void A_manual_investigation_does_not_hold()
    {
        Assert.True(UsageHold.Next(None, [new UsageTrip(T0, UsageTrip.Manual, "asked for by hand")], [], T0).HasNoValue);
    }

    [Fact]
    public void It_ends_by_itself_30_minutes_after_the_signal_clears()
    {
        var hold = UsageHold.Next(None, [Trip(UsageSignal.ReloadStorm, T0)], [Tripped(UsageSignal.ReloadStorm)], T0);
        // Still tripped ten minutes on: the half hour counts from here.
        hold = UsageHold.Next(hold, [], [Tripped(UsageSignal.ReloadStorm)], T0.AddMinutes(10));
        // Cleared at 20 minutes: nothing moves it any more.
        hold = UsageHold.Next(hold, [], [Clear(UsageSignal.ReloadStorm)], T0.AddMinutes(20));

        Assert.True(UsageHold.Live(hold, T0.AddMinutes(39)).HasValue);
        Assert.True(UsageHold.Live(hold, T0.AddMinutes(40)).HasNoValue);
        Assert.True(UsageHold.Next(hold, [], [Clear(UsageSignal.ReloadStorm)], T0.AddMinutes(40)).HasNoValue);
    }

    // With nothing running the checks stop, and the hold still ends on time: no timer needed.
    [Fact]
    public void It_ends_on_time_when_no_check_comes()
    {
        var hold = UsageHold.Next(None, [Trip(UsageSignal.ReloadStorm, T0)], [], T0);

        Assert.Equal(T0 + UsageHold.QuietFor, hold.Value.EndsAt);
        Assert.True(UsageHold.Live(hold, T0.AddMinutes(30)).HasNoValue);
    }

    // A signal that is not a hold signal, tripped, does not keep a hold going.
    [Fact]
    public void Only_a_hold_signal_still_tripped_keeps_it_going()
    {
        var hold = UsageHold.Next(None, [Trip(UsageSignal.ReloadStorm, T0)], [], T0);

        var later = UsageHold.Next(hold, [], [Tripped(UsageSignal.Runaway), Tripped(UsageSignal.FastBurn), Clear(UsageSignal.ReloadStorm)],
            T0.AddMinutes(10));

        Assert.Equal(T0, later.Value.LastTripped);
    }

    [Fact]
    public void A_second_signal_joins_the_same_hold_and_both_reasons_show()
    {
        var hold = UsageHold.Next(None, [Trip(UsageSignal.ReloadStorm, T0, "6 cold reloads in 10 minutes")], [], T0);
        hold = UsageHold.Next(hold, [Trip(UsageSignal.EarlyLimit, T0.AddMinutes(5), "96% used with 2.5 h to the reset")], [],
            T0.AddMinutes(5));

        Assert.Equal(["reload-storm", "early-limit"], hold.Value.Trips.Select(trip => trip.Signal));
        var reason = hold.Value.Reason(Zone);
        Assert.Contains("reload-storm at 14:04: 6 cold reloads in 10 minutes", reason);
        Assert.Contains("early-limit at 14:09: 96% used with 2.5 h to the reset", reason);
        Assert.Contains("lets go at 14:39", reason);
        Assert.Contains("usage-hold off", reason);
    }

    // The same signal tripping again (after it cleared) keeps one entry, its latest.
    [Fact]
    public void The_same_signal_again_keeps_one_entry()
    {
        var hold = UsageHold.Next(None, [Trip(UsageSignal.ReloadStorm, T0, "first")], [], T0);
        hold = UsageHold.Next(hold, [Trip(UsageSignal.ReloadStorm, T0.AddMinutes(8), "second")], [], T0.AddMinutes(8));

        Assert.Equal(["second"], hold.Value.Trips.Select(trip => trip.Summary));
    }

    // A hold that ran out does not lend its old reasons to a new one.
    [Fact]
    public void A_new_hold_after_one_ran_out_starts_fresh()
    {
        var old = UsageHold.Next(None, [Trip(UsageSignal.EarlyLimit, T0)], [], T0);
        var fresh = UsageHold.Next(old, [Trip(UsageSignal.ReloadStorm, T0.AddHours(1))], [], T0.AddHours(1));

        Assert.Equal(["reload-storm"], fresh.Value.Trips.Select(trip => trip.Signal));
    }

    // Let go while the signal stays tripped: no trip comes (Step only trips on a change), so nothing holds again.
    [Fact]
    public void After_letting_go_a_signal_still_tripped_does_not_hold_again()
    {
        Assert.True(UsageHold.Next(None, [], [Tripped(UsageSignal.ReloadStorm)], T0.AddMinutes(1)).HasNoValue);
    }

    // EARLY LIMIT LETS GO ON A FRESH READING (task baf83d68, Petre: "holding should reevaluate based on limit changes. i am
    // changing claude accounts or resetting manually"). On 2026-12-01 the hold held for early-limit from 15:37 at 98%; he
    // switched accounts at 16:00, the reading said 0%, and the hold still sat until 16:30.

    static AlarmCheck Early(double percent, double? threshold = 95) => new(UsageSignal.EarlyLimit, percent, threshold, $"{percent:0}% used");

    static Maybe<UsageHold> EarlyHold() =>
        UsageHold.Next(None, [Trip(UsageSignal.EarlyLimit, T0, "98% used with 2h to the reset")], [Early(98)], T0, T0.AddMinutes(-1));

    [Fact]
    public void An_account_switch_reading_0_percent_ends_an_early_limit_hold_at_once()
    {
        var hold = UsageHold.Next(EarlyHold(), [], [Early(0)], T0.AddMinutes(23), T0.AddMinutes(23));

        Assert.True(hold.HasNoValue);
    }

    // The reading that tripped it, or any older one, says nothing new: the hold stays until a reading after the trip.
    [Fact]
    public void A_reading_older_than_the_trip_does_not_lift_it()
    {
        var hold = UsageHold.Next(EarlyHold(), [], [Early(0)], T0.AddMinutes(1), T0.AddMinutes(-1));

        Assert.True(hold.HasValue);
    }

    // A trip made by hand (`usage-alarm test early-limit`) has no reading behind it and no checks: it holds as before.
    [Fact]
    public void A_check_with_no_reading_time_does_not_lift_it()
    {
        var hold = UsageHold.Next(EarlyHold(), [], [Early(0)], T0.AddMinutes(1));

        Assert.True(hold.HasValue);
    }

    // 95% then 94% must not hold, let go and hold again: the reading has to be LiftMargin under the line.
    [Theory]
    [InlineData(94, true)]
    [InlineData(90.5, true)]
    [InlineData(90, false)]
    [InlineData(40, false)]
    public void It_lifts_only_once_the_reading_is_well_under_the_line(double percent, bool stillHeld)
    {
        var hold = UsageHold.Next(EarlyHold(), [], [Early(percent)], T0.AddMinutes(5), T0.AddMinutes(5));

        Assert.Equal(stillHeld, hold.HasValue);
    }

    // Early limit turned off while it holds: nothing it measures can hold any more.
    [Fact]
    public void Early_limit_turned_off_lifts_its_hold()
    {
        Assert.True(UsageHold.Next(EarlyHold(), [], [Early(98, null)], T0.AddMinutes(5), T0.AddMinutes(5)).HasNoValue);
    }

    // A reload storm in the same hold keeps it: only early limit's reason leaves.
    [Fact]
    public void A_reload_storm_in_the_same_hold_keeps_holding()
    {
        var hold = UsageHold.Next(EarlyHold(), [Trip(UsageSignal.ReloadStorm, T0.AddMinutes(2))], [], T0.AddMinutes(2));

        hold = UsageHold.Next(hold, [], [Early(0), Clear(UsageSignal.ReloadStorm)], T0.AddMinutes(5), T0.AddMinutes(5));

        Assert.Equal(["reload-storm"], hold.Value.Trips.Select(trip => trip.Signal));
        Assert.False(hold.Value.ForEarlyLimit);
        Assert.Equal(T0.AddMinutes(2) + UsageHold.QuietFor, hold.Value.EndsAt);
    }

    // A reload storm hold is never lifted by a reading: the half hour is its rule.
    [Fact]
    public void A_reload_storm_hold_alone_is_not_lifted_by_a_low_reading()
    {
        var hold = UsageHold.Next(None, [Trip(UsageSignal.ReloadStorm, T0)], [], T0);

        Assert.True(UsageHold.Next(hold, [], [Early(0)], T0.AddMinutes(5), T0.AddMinutes(5)).HasValue);
    }

    // The words say a reading can lift it sooner, only when early limit is among its reasons.
    [Fact]
    public void The_reason_says_a_reading_lifts_an_early_limit_hold_sooner()
    {
        Assert.Contains("sooner once a reading shows the limit back", EarlyHold().Value.Reason(Zone));
        Assert.DoesNotContain("sooner", UsageHold.Next(None, [Trip(UsageSignal.ReloadStorm, T0)], [], T0).Value.Reason(Zone));
    }
}
