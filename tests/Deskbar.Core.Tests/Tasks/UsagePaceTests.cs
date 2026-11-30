using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// The pace (step 3 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md; UsagePace's header): the even sum with its
// clamps, the reserves, the week's pace line, the guards (rise by one a minute, a stale reading, the fallback), a hold
// from outside, and the words on the bar.
public class UsagePaceTests
{
    static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test+4", TimeSpan.FromHours(4), "test+4", "test+4");

    // 10:00 UTC; the five-hour window resets at 14:00, four hours on. The week started a day and a half ago (Thursday 22:00).
    static readonly DateTimeOffset T0 = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
    static readonly DateTimeOffset Reset = T0.AddHours(4);
    static readonly DateTimeOffset WeekReset = T0.AddDays(5.5);

    static readonly PaceSettings Five = new(true, 5, 15, 10);

    static UsageReading Read(double percent, double weekPercent = 5, DateTimeOffset? at = null, string status = "allowed") =>
        new(new UsageWindow(percent / 100, Reset, status, at ?? T0), new UsageWindow(weekPercent / 100, WeekReset, "allowed", at ?? T0));

    static UsageEstimate Reckoned(double? percent, double? perBusy, DateTimeOffset? at = null, double? burn = null) =>
        new(at ?? T0, percent, UsageReckoning.Default, burn, null, TimeSpan.Zero, perBusy, 0, ImmutableDictionary<string, SessionLastCall>.Empty);

    static PaceInput Input(UsageReading? reading, UsageEstimate? estimate = null, PaceSettings? settings = null, DateTimeOffset? now = null,
        double setAside = 0, Maybe<string> hold = default) =>
        new(now ?? T0, reading, estimate, settings ?? Five, setAside, hold);

    // --- the sum -----------------------------------------------------------------------------------------------------

    // left 100-15-20 = 65 over 4 h at 5 points an hour a session: 3.25, so 3.
    [Fact]
    public void The_window_is_spent_evenly_to_its_reset()
    {
        var pace = UsagePace.Target(Input(Read(20), Reckoned(null, 5)));

        Assert.Equal(3, pace.Pace);
        Assert.Equal(PaceMode.Even, pace.Mode);
        Assert.Equal(65, pace.Left!.Value, 3);
        Assert.Equal(4, pace.Hours!.Value, 3);
        Assert.True(pace.Binds);
    }

    // A pace that affords more than the setting is the setting.
    [Fact]
    public void The_setting_is_the_ceiling()
    {
        Assert.Equal(5, UsagePace.Target(Input(Read(0), Reckoned(null, 3), now: Reset.AddMinutes(-40))).Pace);
    }

    // A remainder worth less than one session still lets one work: the reserve, not the sum, is the hard stop.
    [Fact]
    public void A_remainder_under_one_session_still_gives_one()
    {
        var pace = UsagePace.Target(Input(Read(80), Reckoned(null, 20)));

        Assert.Equal(1, pace.Pace);
        Assert.Equal(PaceMode.Even, pace.Mode);
    }

    // Inside the 15% reserve, Deskbar's own work stops.
    [Fact]
    public void Inside_the_reserve_the_pace_is_0()
    {
        var pace = UsagePace.Target(Input(Read(85), Reckoned(null, 5)));

        Assert.Equal(0, pace.Pace);
        Assert.Equal(PaceMode.Reserve, pace.Mode);
        Assert.True(pace.Stops);
        Assert.Contains("15% kept for you", pace.Why);
    }

    // A refused window is used up, whatever its figure says.
    [Fact]
    public void A_refused_window_counts_as_used_up()
    {
        Assert.Equal(0, UsagePace.Target(Input(Read(40, status: "rejected"))).Pace);
    }

    // perBusy never goes under the floor (an hour where only chat spent), and is the default until the reckoning has one.
    [Fact]
    public void PerBusy_has_a_floor_and_a_default()
    {
        Assert.Equal(UsagePace.PerBusyFloor, UsagePace.Target(Input(Read(20), Reckoned(null, 0.1))).PerBusy);
        Assert.Equal(UsagePace.PerBusyDefault, UsagePace.Target(Input(Read(20))).PerBusy);
    }

    // `hours` never goes under half an hour: 65 points at 30 an hour a session over 0.5 h would be 4.3; over 1 minute it
    // would be every session at once.
    [Fact]
    public void Hours_never_go_under_half_an_hour()
    {
        var pace = UsagePace.Target(Input(Read(20), Reckoned(null, 30), now: Reset.AddMinutes(-1)));

        Assert.Equal(0.5, pace.Hours!.Value, 3);
        Assert.Equal(4, pace.Pace);
    }

    // The dead reckoning summed after the reading is what `used` is; one summed before the reading is not.
    [Fact]
    public void Used_is_the_reckoning_when_it_is_newer_than_the_reading()
    {
        Assert.Equal(60, UsagePace.Target(Input(Read(20), Reckoned(60, 5, T0.AddMinutes(1)))).Used);
        Assert.Equal(20, UsagePace.Target(Input(Read(20), Reckoned(60, 5, T0.AddMinutes(-1)))).Used);
    }

    // Past the reset, what was spent since it counts, over a whole window.
    [Fact]
    public void Past_the_reset_the_sum_starts_a_new_window()
    {
        var pace = UsagePace.Target(Input(Read(99), Reckoned(10, 5, Reset.AddMinutes(5)), now: Reset.AddMinutes(5)));

        Assert.Equal(10, pace.Used);
        Assert.Equal(5, pace.Hours!.Value, 3);
        Assert.Equal(3, pace.Pace);
    }

    // An estimate summed before the reset still holds the old window's share: past the reset it is not used, so the pace
    // does not read the reserve until the next sum (review of step 3).
    [Fact]
    public void Past_the_reset_an_estimate_from_before_it_is_not_used()
    {
        var pace = UsagePace.Target(Input(Read(90), Reckoned(90, 5, Reset.AddMinutes(-1)), now: Reset.AddMinutes(2)));

        Assert.Equal(0, pace.Used);
        Assert.Equal(PaceMode.Even, pace.Mode);
    }

    // The keep-warm set-aside (task c7626c04) comes out of `left`, so the hold comes that much sooner.
    [Fact]
    public void The_keep_warm_set_aside_comes_out_of_left()
    {
        Assert.Equal(1, UsagePace.Target(Input(Read(70), Reckoned(null, 5))).Pace);
        var held = UsagePace.Target(Input(Read(70), Reckoned(null, 5), setAside: 15));
        Assert.Equal(0, held.Pace);
        Assert.Contains("keep-warm", held.Why);
    }

    // --- the week ----------------------------------------------------------------------------------------------------

    // A day and a half of seven is 21%: 25% is under the line plus 10 and does not bind; 35% is over it and halves.
    [Fact]
    public void The_week_halves_the_pace_only_above_its_line()
    {
        Assert.Equal(PaceMode.Even, UsagePace.Target(Input(Read(0, weekPercent: 25), Reckoned(null, 3))).Mode);
        var halved = UsagePace.Target(Input(Read(0, weekPercent: 35), Reckoned(null, 3)));
        Assert.Equal(PaceMode.WeekLine, halved.Mode);
        Assert.Equal(2, halved.Pace);
    }

    [Fact]
    public void Inside_the_weekly_reserve_the_pace_is_0()
    {
        var pace = UsagePace.Target(Input(Read(0, weekPercent: 91)));

        Assert.Equal(0, pace.Pace);
        Assert.Equal(PaceMode.WeekReserve, pace.Mode);
    }

    // --- off, the fallback, a hold -------------------------------------------------------------------------------------

    [Fact]
    public void Off_or_never_read_the_cap_is_the_setting()
    {
        Assert.Equal((5, PaceMode.Off), Shape(UsagePace.Target(Input(Read(85), settings: Five with { On = false }))));
        Assert.Equal((5, PaceMode.NoReading), Shape(UsagePace.Target(Input(null))));
        Assert.Equal((5, PaceMode.NoReading), Shape(UsagePace.Target(Input(new UsageReading(null, null)))));
    }

    // The usage watch's hold (ClaudeSessions.PaceHold) wins over everything, pacing off included.
    [Fact]
    public void A_hold_from_outside_stops_everything_with_its_reason()
    {
        var pace = UsagePace.Next(Maybe<PaceDecision>.None, Input(Read(0), settings: Five with { On = false }, hold: "fast burn"));

        Assert.Equal(0, pace.Pace);
        Assert.Equal(PaceMode.Held, pace.Mode);
        Assert.Equal("fast burn", pace.Why);
    }

    // The reserve stop (task 543e147b) asks the reserve's question with the hold left out: a burst trips the alarm first,
    // then passes 85%, and the stop must still fire (found by the usage watch's session).
    [Fact]
    public void The_reserve_is_seen_while_a_hold_is_on()
    {
        var input = Input(Read(90), hold: "fast burn");

        Assert.Equal(PaceMode.Held, UsagePace.Target(input).Mode);
        Assert.Equal(PaceMode.Reserve, UsagePace.Reserve(input).Value.Mode);
    }

    // "i want 85 to hold either way": pacing off does not turn the reserve off.
    [Fact]
    public void The_reserve_is_seen_with_pacing_off() =>
        Assert.Equal(PaceMode.Reserve, UsagePace.Reserve(Input(Read(90), settings: Five with { On = false })).Value.Mode);

    [Fact]
    public void Below_the_line_there_is_no_reserve_hold_or_not() =>
        Assert.True(UsagePace.Reserve(Input(Read(60), hold: "fast burn")).HasNoValue);

    [Fact]
    public void The_weekly_reserve_counts_too() =>
        Assert.Equal(PaceMode.WeekReserve, UsagePace.Reserve(Input(Read(20, weekPercent: 95))).Value.Mode);

    // --- the guards --------------------------------------------------------------------------------------------------

    // Down at once, up by one a minute.
    [Fact]
    public void The_pace_falls_at_once_and_rises_by_one_a_minute()
    {
        var low = UsagePace.Next(Maybe<PaceDecision>.None, Input(Read(80), Reckoned(null, 5)));
        Assert.Equal(1, low.Pace);

        var soon = UsagePace.Next(low, Input(Read(0, at: T0.AddSeconds(30)), Reckoned(null, 3), now: T0.AddSeconds(30)));
        Assert.Equal(1, soon.Pace);
        Assert.Equal(5, soon.Target);

        var minute = UsagePace.Next(soon, Input(Read(0, at: T0.AddMinutes(1)), Reckoned(null, 3), now: T0.AddMinutes(1)));
        Assert.Equal(2, minute.Pace);
        var again = UsagePace.Next(minute, Input(Read(0, at: T0.AddMinutes(1)), Reckoned(null, 3), now: T0.AddMinutes(1)));
        Assert.Equal(2, again.Pace);

        var fall = UsagePace.Next(again, Input(Read(85, at: T0.AddMinutes(1.5)), now: T0.AddMinutes(1.5)));
        Assert.Equal(0, fall.Pace);
    }

    // A reading older than 15 minutes does not raise the pace; after a restart, with no pace before, it gives 1 at most.
    [Fact]
    public void A_stale_reading_does_not_raise_the_pace()
    {
        var late = T0.AddMinutes(20);
        var fresh = UsagePace.Next(Maybe<PaceDecision>.None, Input(Read(0), Reckoned(null, 3), now: late));
        Assert.Equal(1, fresh.Pace);
        Assert.Contains("until the meter reads again", fresh.Why);

        var before = UsagePace.Next(Maybe<PaceDecision>.None, Input(Read(60), Reckoned(null, 5)));
        Assert.Equal(1, before.Pace);
        Assert.Equal(1, UsagePace.Next(before, Input(Read(0), Reckoned(null, 3), now: late)).Pace);
    }

    // --- the words -----------------------------------------------------------------------------------------------------

    [Fact]
    public void The_bar_line_says_the_pace_and_what_waits()
    {
        var line = new UsageLine("5h 44%", " · resets 18:00", "week 7%", "Claude usage.", UsageLevel.Calm);
        var pace = UsagePace.Target(Input(Read(20), Reckoned(null, 5, burn: 40)));

        var shown = UsagePace.WithPace(line, pace, 4, Zone);

        Assert.Equal("5h 44% · resets 18:00 · pace 3 of 5 · 4 wait", shown.Left);
        Assert.Contains("runs out at 16:00", shown.Tip);
        Assert.Equal(line, UsagePace.WithPace(line, UsagePace.Target(Input(null)), 4, Zone));
    }

    // The usage watch's hold reads "held", not "pace 0 of 5", and its reason is the tooltip's (usage watch section 3).
    [Fact]
    public void A_held_pace_says_held_with_the_reason_in_the_tooltip()
    {
        var line = new UsageLine("5h 44%", " · resets 18:00", "week 7%", "Claude usage.", UsageLevel.Calm);
        var held = UsagePace.Target(Input(Read(20), Reckoned(null, 5), hold: Maybe.From("the usage alarm holds Deskbar's own work (fast-burn)")));

        var shown = UsagePace.WithPace(line, held, 2, Zone);

        Assert.Equal("5h 44% · resets 18:00 · held · 2 wait", shown.Left);
        Assert.Contains("Held: the usage alarm holds Deskbar's own work (fast-burn).", shown.Tip);
        Assert.Contains("2 starts and resumes wait for a slot.", shown.Tip);
        Assert.DoesNotContain("pace 0", shown.Left);
    }

    // A held task's line names what holds it and until when (task baf83d68, item 5). On 2026-11-30 the bare words
    // "usage pace" at 10% of a fresh window read as a bug; the pace was 1 because the window burned fast and three of
    // Petre's own sessions took that slot.
    [Fact]
    public void A_queued_line_says_the_pace_and_how_many_run()
    {
        var pace = UsagePace.Target(Input(Read(20), Reckoned(null, 5)));

        Assert.Equal("pace 3 of 5, 4 running", UsagePace.QueuedReason(pace, 4, Maybe.From(Reset), Zone));
    }

    [Fact]
    public void A_queued_line_inside_the_reserve_says_until_the_reset()
    {
        var reserve = UsagePace.Target(Input(Read(90), Reckoned(null, 5)));

        Assert.Equal(PaceMode.Reserve, reserve.Mode);
        // The reset is 14:00 UTC, 18:00 in the test's zone.
        Assert.Equal("usage reserve until the 18:00 reset", UsagePace.QueuedReason(reserve, 2, Maybe.From(Reset), Zone));
        Assert.Equal("usage reserve", UsagePace.QueuedReason(reserve, 2, Maybe<DateTimeOffset>.None, Zone));
    }

    [Fact]
    public void A_queued_line_under_the_week_reserve_names_the_day()
    {
        var week = UsagePace.Target(Input(Read(20, weekPercent: 95), Reckoned(null, 5)));

        Assert.Equal(PaceMode.WeekReserve, week.Mode);
        // Friday 22:00 UTC is Saturday 02:00 in the test's zone.
        Assert.Equal("week reserve until Sat 02:00", UsagePace.QueuedReason(week, 0, Maybe.From(WeekReset), Zone));
    }

    [Fact]
    public void A_queued_line_under_the_alarm_says_until_the_hold_ends()
    {
        var held = UsagePace.Target(Input(Read(20), Reckoned(null, 5), hold: Maybe.From("the usage alarm holds Deskbar's own work (fast-burn)")));

        Assert.Equal("usage held until 14:41", UsagePace.QueuedReason(held, 3, Maybe.From(T0.AddMinutes(41)), Zone));
    }

    static (int, PaceMode) Shape(PaceDecision decision) => (decision.Pace, decision.Mode);
}
