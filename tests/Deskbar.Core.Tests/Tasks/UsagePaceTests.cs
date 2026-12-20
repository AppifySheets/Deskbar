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
        double setAside = 0, Maybe<string> hold = default, Maybe<string> busy = default) =>
        new(now ?? T0, reading, estimate, settings ?? Five, setAside, hold, Busy: busy);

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

    // `hours` never goes under half an hour: a minute before the reset the reserve has shrunk to 5, so 75 points at 40 an
    // hour a session over 0.5 h is 3.75; over 1 minute it would be every session at once.
    [Fact]
    public void Hours_never_go_under_half_an_hour()
    {
        var pace = UsagePace.Target(Input(Read(20), Reckoned(null, 40), now: Reset.AddMinutes(-1)));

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

    // The keep-warm set-aside (task c7626c04) slows the even sum: 65 points at 5 an hour a session over 4 h is 3 sessions,
    // and with 25 of them set aside 40 is 2.
    [Fact]
    public void The_keep_warm_set_aside_slows_the_sum()
    {
        Assert.Equal(3, UsagePace.Target(Input(Read(20), Reckoned(null, 5))).Pace);
        var slowed = UsagePace.Target(Input(Read(20), Reckoned(null, 5), setAside: 25));
        Assert.Equal(2, slowed.Pace);
        Assert.StartsWith("65 points left, less 25 kept for keep-warm, over 4.0 h", slowed.Why);
    }

    // ...but it never moves the reserve line (task ec032b42): on 2026-11-30 a 4.4-point set-aside put the stop at 81%, not
    // 85%. At 84% with 10 points set aside the pace is still 1; at 85% it is the reserve, and the words name no keep-warm.
    [Fact]
    public void The_keep_warm_set_aside_does_not_move_the_reserve_line()
    {
        var under = UsagePace.Target(Input(Read(84), Reckoned(null, 5), setAside: 10));
        Assert.Equal(1, under.Pace);
        Assert.Equal(PaceMode.Even, under.Mode);
        Assert.EndsWith("affords 0.0 sessions", under.Why);
        var inside = UsagePace.Target(Input(Read(85), Reckoned(null, 5), setAside: 10));
        Assert.Equal(PaceMode.Reserve, inside.Mode);
        Assert.DoesNotContain("keep-warm", inside.Why);
    }

    // --- the reserve shrinks toward the reset (task ec032b42) ----------------------------------------------------------

    // The setting until two hours before the reset, evenly down to 5 at one hour, then 5. A setting at or under 5 stays.
    [Theory]
    [InlineData(15, 5.0, 15)]
    [InlineData(15, 2.0, 15)]
    [InlineData(15, 1.5, 10)]
    [InlineData(15, 1.0, 5)]
    [InlineData(15, 0.2, 5)]
    [InlineData(15, 0.0, 5)]
    [InlineData(25, 1.5, 15)]
    [InlineData(5, 0.5, 5)]
    [InlineData(3, 0.5, 3)]
    [InlineData(0, 0.5, 0)]
    public void The_five_hour_reserve_shrinks_toward_the_reset(int setting, double hoursToReset, double expected)
    {
        Assert.Equal(expected, UsagePace.ReserveAt(setting, hoursToReset), 3);
    }

    // 2026-11-30, 18:56: 81% with 54 minutes to the reset stopped four sessions. With the reserve shrunk to 5 the window
    // is not inside it; at 95% it is, and the words say the reserve has shrunk from the setting.
    [Fact]
    public void Near_the_reset_the_reserve_line_is_95()
    {
        var late = Reset.AddMinutes(-54);
        var at81 = UsagePace.Target(Input(Read(81, at: late), Reckoned(null, 5, late), now: late, setAside: 4.4));
        Assert.Equal(PaceMode.Even, at81.Mode);
        Assert.Equal(14, at81.Left!.Value, 3);
        var at95 = UsagePace.Target(Input(Read(95, at: late), Reckoned(null, 5, late), now: late));
        Assert.Equal(PaceMode.Reserve, at95.Mode);
        Assert.Contains("inside the 5% kept for you (15%, shrinking to 5% in the last hour before the reset)", at95.Why);
    }

    // With hours to go the full setting holds: 86% four hours before the reset is inside it, and the words are the plain ones.
    [Fact]
    public void Early_in_the_window_the_reserve_is_the_setting()
    {
        var pace = UsagePace.Target(Input(Read(86), Reckoned(null, 5)));
        Assert.Equal(PaceMode.Reserve, pace.Mode);
        Assert.EndsWith("inside the 15% kept for you", pace.Why);
    }

    // The reserve stop is asked through Reserve, so it follows the shrinking line too: 88% inside it with four hours to
    // go, outside it with half an hour.
    [Fact]
    public void The_reserve_question_follows_the_shrinking_line()
    {
        Assert.True(UsagePace.Reserve(Input(Read(88), Reckoned(null, 5))).HasValue);
        var late = Reset.AddMinutes(-30);
        Assert.False(UsagePace.Reserve(Input(Read(88, at: late), Reckoned(null, 5, late), now: late)).HasValue);
    }

    // --- a cold session's wake (task 7b445bda, Petre's "A: hold cold wakes past 85%") ---------------------------------

    // Half an hour before the reset the pace's line has shrunk to 95%, so 88% is outside the reserve, but a cold wake still
    // waits: the setting's own line, 85%, holds it. 2026-12-08 climbed from 87% to 100% on exactly these wakes.
    [Fact]
    public void A_cold_wake_waits_past_the_settings_line_while_the_reserve_has_shrunk()
    {
        var late = Reset.AddMinutes(-30);
        var input = Input(Read(88, at: late), Reckoned(null, 5, late), now: late);

        Assert.True(UsagePace.Reserve(input).HasNoValue);
        var why = UsagePace.ColdWakeHeld(input, 1.2);
        Assert.True(why.HasValue);
        Assert.Contains("88%", why.Value);
        Assert.Contains("85%", why.Value);
    }

    // Below the line with room for its cost, a cold wake goes.
    [Fact]
    public void A_cold_wake_goes_below_the_line() =>
        Assert.True(UsagePace.ColdWakeHeld(Input(Read(60), Reckoned(null, 5)), 1.2).HasNoValue);

    // Its own cost counts: at 84% a wake of two points would end past 85%, so it waits; one of half a point goes.
    [Fact]
    public void A_cold_wake_that_would_cross_the_line_waits()
    {
        Assert.True(UsagePace.ColdWakeHeld(Input(Read(84), Reckoned(null, 5)), 2).HasValue);
        Assert.True(UsagePace.ColdWakeHeld(Input(Read(84), Reckoned(null, 5)), 0.5).HasNoValue);
    }

    // Reloads admitted but not yet on the meter count too: at 82% with three points of them, a one-point wake waits.
    [Fact]
    public void A_cold_wake_counts_the_reloads_not_yet_on_the_meter() =>
        Assert.True(UsagePace.ColdWakeHeld(Input(Read(82), Reckoned(null, 5)) with { Reloading = 3 }, 1).HasValue);

    // The reckoning, summed after the reading, is what counts: a reading of 83% reckoned up to 86% since holds it.
    [Fact]
    public void A_cold_wake_reads_the_reckoning() =>
        Assert.True(UsagePace.ColdWakeHeld(Input(Read(83), Reckoned(86, 5, T0.AddMinutes(5)), now: T0.AddMinutes(5)), 0.5).HasValue);

    // "i want 85 to hold either way": pacing off, the usage alarm's hold and the busy machine change nothing here.
    [Fact]
    public void A_cold_wake_waits_with_pacing_off_held_or_busy()
    {
        Assert.True(UsagePace.ColdWakeHeld(Input(Read(90), settings: Five with { On = false }), 1).HasValue);
        Assert.True(UsagePace.ColdWakeHeld(Input(Read(90), hold: "fast burn"), 1).HasValue);
        Assert.True(UsagePace.ColdWakeHeld(Input(Read(90), busy: "busy"), 1).HasValue);
    }

    // The line is the setting's: with a 25% reserve it is 75%.
    [Fact]
    public void A_cold_wake_follows_the_reserve_setting() =>
        Assert.True(UsagePace.ColdWakeHeld(Input(Read(78), settings: Five with { Reserve = 25 }), 0.5).HasValue);

    // No reading, nothing to hold on: the wake goes, as the pace's fallback lets it.
    [Fact]
    public void A_cold_wake_goes_without_a_reading() =>
        Assert.True(UsagePace.ColdWakeHeld(Input(null), 5).HasNoValue);

    // Past the window's reset the reckoning since the reset counts, so the wakes go again.
    [Fact]
    public void A_cold_wake_goes_after_the_reset() =>
        Assert.True(UsagePace.ColdWakeHeld(Input(Read(95), Reckoned(3, 5, Reset.AddMinutes(10)), now: Reset.AddMinutes(10)), 1).HasNoValue);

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
        Assert.Equal((5, PaceMode.Off), Shape(UsagePace.Target(Input(Read(84), settings: Five with { On = false }))));
        Assert.Equal((5, PaceMode.NoReading), Shape(UsagePace.Target(Input(null))));
        Assert.Equal((5, PaceMode.NoReading), Shape(UsagePace.Target(Input(new UsageReading(null, null)))));
    }

    // Pacing off still keeps the reserve (Deskbar task dafcfa83): on 2026-12-05 at 99% with pacing off, the pull request
    // watch's "merged" nudges woke three sessions, and the reserve stop cut one off 12 s later. Off switches off the even sum
    // and the week's line, never the reserves: at 85% four hours before the reset, and at 99% in the last hour (where the
    // reserve has shrunk to 5), the pace is the reserve's 0 with its words; a week inside its reserve is 0 too.
    [Fact]
    public void Pacing_off_still_keeps_the_reserve()
    {
        var off = Five with { On = false };
        var at85 = UsagePace.Next(Maybe<PaceDecision>.None, Input(Read(85), settings: off));
        Assert.Equal((0, PaceMode.Reserve), Shape(at85));
        Assert.True(at85.Stops);
        Assert.EndsWith("inside the 15% kept for you", at85.Why);

        var late = Reset.AddMinutes(-17);
        Assert.Equal((0, PaceMode.Reserve), Shape(UsagePace.Next(Maybe<PaceDecision>.None, Input(Read(99, at: late), settings: off, now: late))));
        Assert.Equal((0, PaceMode.WeekReserve), Shape(UsagePace.Target(Input(Read(0, weekPercent: 91), settings: off))));
        // Off does not take up the pacing's own sum: high in the window but outside the reserve, and above the week's
        // line, it is still the setting.
        Assert.Equal((5, PaceMode.Off), Shape(UsagePace.Target(Input(Read(80, weekPercent: 35), Reckoned(null, 20), settings: off))));
    }

    // Out of the reserve, pacing off climbs back to the setting one a minute, as out of a busy spell and as pacing on's rise
    // guard does (review of the branch): straight to the setting, every held wake and queued resume went in one poll, right
    // at the line, where the reserve stop could cut them again.
    [Fact]
    public void Pacing_off_climbs_out_of_the_reserve_one_a_minute()
    {
        var off = Five with { On = false };
        var inside = UsagePace.Next(Maybe<PaceDecision>.None, Input(Read(90), settings: off));
        PaceInput After(double minutes) =>
            Input(Read(90), Reckoned(2, 5, Reset.AddMinutes(minutes)), settings: off, now: Reset.AddMinutes(minutes));
        var first = UsagePace.Next(inside, After(1));
        var sameMinute = UsagePace.Next(first, After(1.5));
        var second = UsagePace.Next(sameMinute, After(2));
        var climbed = Enumerable.Range(3, 3).Aggregate(second, (d, m) => UsagePace.Next(d, After(m)));

        Assert.Equal((0, PaceMode.Reserve), Shape(inside));
        Assert.Equal((1, PaceMode.Off), Shape(first));
        Assert.EndsWith("rising to it by one a minute after the usage reserve", first.Why);
        Assert.Equal(1, sameMinute.Pace);
        Assert.Equal(2, second.Pace);
        Assert.EndsWith("after the usage reserve", second.Why);
        Assert.Equal((5, PaceMode.Off), Shape(climbed));
        Assert.Equal("pacing is off, so the cap is the setting", climbed.Why);
    }

    // Outside the reserve the Off decision carries the window's room to the line (Left), so the carry-on margin
    // (ReserveStop.MayCarryOn) holds with pacing off too: just under the line no carry-on goes, with the margin it does.
    [Fact]
    public void Pacing_off_keeps_the_carry_on_margin()
    {
        var off = Five with { On = false };
        var justUnder = UsagePace.Target(Input(Read(83), settings: off));
        var clear = UsagePace.Target(Input(Read(70), settings: off));

        Assert.Equal((5, PaceMode.Off), Shape(justUnder));
        Assert.Equal(2, justUnder.Left!.Value, 3);
        Assert.False(ReserveStop.MayCarryOn(justUnder.Pace, justUnder.Left));
        Assert.True(ReserveStop.MayCarryOn(clear.Pace, clear.Left));
        // No reading at all: no numbers, and the margin does not bind, as before.
        Assert.Null(UsagePace.Target(Input(null, settings: off)).Left);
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

    // The machine-busy hold (task c454d19a, MachineLoad): 0 with the load in words, pacing off included.
    [Fact]
    public void A_busy_machine_stops_Deskbars_own_work_with_the_load_in_words()
    {
        var pace = UsagePace.Next(Maybe<PaceDecision>.None, Input(Read(0), settings: Five with { On = false }, busy: "the machine is busy: the CPU averaged 91% over the last 2 minutes"));

        Assert.Equal((0, PaceMode.Busy), Shape(pace));
        Assert.True(pace.Stops);
        Assert.Equal("machine busy", UsagePace.QueuedReason(pace, Maybe<DateTimeOffset>.None, Zone));
    }

    // The reserve stop must still see the reserve while the machine is busy, as it does while a hold is on.
    [Fact]
    public void The_reserve_is_seen_while_the_machine_is_busy() =>
        Assert.Equal(PaceMode.Reserve, UsagePace.Reserve(Input(Read(90), busy: "busy")).Value.Mode);

    // Out of a busy spell the pace climbs one a minute, so the sessions told to wait carry on one at a time; with pacing
    // off too, where the setting would otherwise come back at once.
    [Fact]
    public void Out_of_a_busy_spell_the_pace_climbs_one_a_minute_even_with_pacing_off()
    {
        var off = Five with { On = false };
        var busy = UsagePace.Next(Maybe<PaceDecision>.None, Input(Read(0), settings: off, busy: "busy"));
        var first = UsagePace.Next(busy, Input(Read(0), settings: off, now: T0.AddMinutes(5)));
        var sameMinute = UsagePace.Next(first, Input(Read(0), settings: off, now: T0.AddMinutes(5.5)));
        var next = UsagePace.Next(sameMinute, Input(Read(0), settings: off, now: T0.AddMinutes(6)));
        var climbed = Enumerable.Range(7, 3).Aggregate(next, (d, m) => UsagePace.Next(d, Input(Read(0), settings: off, now: T0.AddMinutes(m))));

        Assert.Equal((1, PaceMode.Off), Shape(first));
        Assert.Equal(1, sameMinute.Pace);
        Assert.Equal(2, next.Pace);
        Assert.Equal((5, PaceMode.Off), Shape(climbed));
        Assert.Equal("pacing is off, so the cap is the setting", climbed.Why);
    }

    // While the load stays calm (MachineLoad.Calm) the climb out of a busy spell steps every 15 seconds, and drops back to
    // one a minute the moment it is not (Deskbar task b4030bec: nine minutes from 0 to 10 with the CPU at 26%).
    [Fact]
    public void Out_of_a_busy_spell_a_calm_machine_climbs_every_fifteen_seconds()
    {
        var off = Five with { On = false };
        PaceInput At(double seconds, bool calm) => Input(Read(0), settings: off, now: T0.AddMinutes(5).AddSeconds(seconds)) with { Calm = calm };
        var busy = UsagePace.Next(Maybe<PaceDecision>.None, Input(Read(0), settings: off, busy: "busy"));
        var first = UsagePace.Next(busy, At(0, calm: true));
        var second = UsagePace.Next(first, At(15, calm: true));
        var third = UsagePace.Next(second, At(30, calm: true));
        var loaded = UsagePace.Next(third, At(45, calm: false));
        var minute = UsagePace.Next(loaded, At(90, calm: false));

        Assert.Equal((1, PaceMode.Off), Shape(first));
        Assert.Equal(2, second.Pace);
        Assert.Equal(3, third.Pace);
        Assert.EndsWith("rising to it by one every 15 seconds while the load stays low after the machine was busy", third.Why);
        Assert.Equal(3, loaded.Pace);
        Assert.EndsWith("rising to it by one a minute after the machine was busy", loaded.Why);
        Assert.Equal(4, minute.Pace);
    }

    // With pacing on the climb out of a spell goes through the rise guard, and is just as fast while calm.
    [Fact]
    public void With_pacing_on_a_calm_machine_climbs_every_fifteen_seconds_after_a_spell()
    {
        var busy = UsagePace.Next(Maybe<PaceDecision>.None, Input(Read(0), busy: "busy"));
        var first = UsagePace.Next(busy, Input(Read(0), now: T0.AddMinutes(1)) with { Calm = true });
        var second = UsagePace.Next(first, Input(Read(0), now: T0.AddMinutes(1).AddSeconds(15)) with { Calm = true });
        var loaded = UsagePace.Next(first, Input(Read(0), now: T0.AddMinutes(1).AddSeconds(15)));

        Assert.Equal(1, first.Pace);
        Assert.Equal(2, second.Pace);
        Assert.Equal(1, loaded.Pace);
        Assert.EndsWith("after the machine was busy", first.Why);
    }

    // Deskbar-reports #47 ("usage limit when i'm at 3%"): while the pace climbs back after a busy spell, what holds the work
    // is the machine, so the queued reason starts with the machine's words, not the usage pace's; at the top of the climb
    // the sum's own words come back.
    [Fact]
    public void The_climb_after_a_busy_spell_is_named_as_the_machine_not_the_usage()
    {
        var busy = UsagePace.Next(Maybe<PaceDecision>.None, Input(Read(0), busy: "busy"));
        var first = UsagePace.Next(busy, Input(Read(0), now: T0.AddMinutes(1)));
        var top = Enumerable.Range(2, 10).Aggregate(first, (d, m) => UsagePace.Next(d, Input(Read(0), now: T0.AddMinutes(m))));
        var climbing = UsagePace.QueuedReason(first, Maybe<DateTimeOffset>.None, Zone);

        Assert.True(UsagePace.ClimbsBackAfterBusy(first));
        Assert.Equal("machine busy until just now, the pace climbs back: 1 session now, 5 at most", climbing);
        Assert.False(UsagePace.IsUsageReason(climbing));
        Assert.Equal(Maybe.From(CarryOnHold.Machine), CarryOnWait.HoldOf(CarryOnWait.LineFor(BusyPause.CarryOnLine, Maybe.From(climbing)).Value));
        Assert.True(MachineLoadReport.WaitsForMachine(UsagePace.ResumeQueuedLine + climbing, readsQueue: true));
        Assert.False(UsagePace.ClimbsBackAfterBusy(top));
        Assert.Equal(top.Target, top.Pace);
    }

    // Calm says nothing about the usage: out of the reserve the climb stays one a minute.
    [Fact]
    public void Out_of_the_reserve_a_calm_machine_still_climbs_one_a_minute()
    {
        var off = Five with { On = false };
        var reserve = UsagePace.Next(Maybe<PaceDecision>.None, Input(Read(90), settings: off));
        var first = UsagePace.Next(reserve, Input(Read(10), settings: off, now: T0.AddMinutes(5)) with { Calm = true });
        var soon = UsagePace.Next(first, Input(Read(10), settings: off, now: T0.AddMinutes(5).AddSeconds(15)) with { Calm = true });

        Assert.True(first.Pace < first.Target);
        Assert.Equal(first.Pace, soon.Pace);
    }

    // A stale reading after a busy spell gives 1, not Busy's 0 kept for ever: with every session paused and nothing queued
    // the meter reads nothing, so it would never become fresh (review of the branch).
    [Fact]
    public void A_stale_reading_after_a_busy_spell_gives_one_not_zero()
    {
        var busy = UsagePace.Next(Maybe<PaceDecision>.None, Input(Read(20, at: T0), busy: "busy"));
        var after = UsagePace.Next(busy, Input(Read(20, at: T0), now: T0.AddMinutes(30)));

        Assert.Equal(1, after.Pace);
    }

    // Pacing off without a busy spell before still gives the setting at once.
    [Fact]
    public void Pacing_off_gives_the_setting_at_once_without_a_busy_spell() =>
        Assert.Equal(5, UsagePace.Next(Maybe<PaceDecision>.None, Input(Read(0), settings: Five with { On = false })).Pace);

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

    // --- priority tasks (Deskbar task 861bbb5a) ----------------------------------------------------------------------

    // Deskbar task 861bbb5a: 90% is past the ordinary 85% reserve but not inside the last 5% a priority task leaves.
    [Fact]
    public void A_priority_task_is_not_held_at_ninety_percent() =>
        Assert.True(UsagePace.PriorityHeld(Input(Read(90))).HasNoValue);

    // Deskbar task 861bbb5a: 96% leaves under 5 points of the five-hour window.
    [Fact]
    public void A_priority_task_is_held_in_the_last_five_percent_of_the_five_hours() =>
        Assert.Equal(PaceMode.Reserve, UsagePace.PriorityHeld(Input(Read(96))).Value.Mode);

    // Deskbar task 861bbb5a: the week has the same line.
    [Fact]
    public void A_priority_task_is_held_in_the_last_five_percent_of_the_week() =>
        Assert.Equal(PaceMode.WeekReserve, UsagePace.PriorityHeld(Input(Read(20, weekPercent: 96))).Value.Mode);

    // Deskbar task 861bbb5a: a user who keeps less than 5 points back keeps that, so the line moves to 97%.
    [Fact]
    public void A_smaller_user_reserve_moves_the_priority_line()
    {
        var three = Five with { Reserve = 3, WeekReserve = 3 };

        Assert.True(UsagePace.PriorityHeld(Input(Read(96), settings: three)).HasNoValue);
        Assert.Equal(PaceMode.Reserve, UsagePace.PriorityHeld(Input(Read(97), settings: three)).Value.Mode);
    }

    // Deskbar task 861bbb5a: the usage watch's hold and the busy hold are the ones a priority task goes past.
    [Fact]
    public void A_hold_and_a_busy_machine_do_not_hold_a_priority_task() =>
        Assert.True(UsagePace.PriorityHeld(Input(Read(50), hold: "fast burn", busy: "busy")).HasNoValue);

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
    public void A_queued_line_says_the_pace()
    {
        var pace = UsagePace.Target(Input(Read(20), Reckoned(null, 5)));

        Assert.Equal("usage pace allows 3 sessions now, 5 at most", UsagePace.QueuedReason(pace, Maybe.From(Reset), Zone));
    }

    // Task d5ffd8e0: in a busy spell the usage is asked alone. A pace at its ceiling holds nothing back, so the full slots
    // are the cap's and no usage reason is given (the wakes stay under "Waiting for a slot"); a pace under it is the usage's.
    [Fact]
    public void Beside_a_busy_machine_only_a_pace_under_its_ceiling_is_the_usage()
    {
        var under = UsagePace.Target(Input(Read(20), Reckoned(null, 5)));
        var ceiling = under with { Pace = under.Max };

        Assert.Equal(Maybe.From("usage pace allows 3 sessions now, 5 at most"), UsagePace.UsageHoldsBesideBusy(under, Maybe.From(Reset), Zone));
        Assert.Equal(Maybe<string>.None, UsagePace.UsageHoldsBesideBusy(ceiling, Maybe.From(Reset), Zone));
        Assert.True(UsagePace.UsageHoldsBesideBusy(under with { Pace = 0, Mode = PaceMode.WeekReserve }, Maybe.From(Reset), Zone).HasValue);
    }

    // Task ff885580: the Inbox reads a waiting line's reason to tell a wait for the usage from a wait for a slot. Every
    // mode's words but the busy machine's are a usage reason, with and without a time; the cap's and the reload spread's
    // words (ClaudeSessions', ReloadSpread's) are not.
    [Fact]
    public void Every_usage_mode_words_its_queued_line_as_a_usage_reason()
    {
        var pace = UsagePace.Target(Input(Read(20), Reckoned(null, 5)));
        var usage = Enum.GetValues<PaceMode>().Where(mode => mode != PaceMode.Busy).ToList();

        Assert.All(usage.SelectMany(mode => new[] { Maybe.From(Reset), Maybe<DateTimeOffset>.None }
                .Select(until => UsagePace.QueuedReason(pace with { Mode = mode }, until, Zone, Maybe.From("fast-burn")))),
            reason => Assert.True(UsagePace.IsUsageReason(reason), reason));
        Assert.False(UsagePace.IsUsageReason(UsagePace.QueuedReason(pace with { Mode = PaceMode.Busy }, Maybe<DateTimeOffset>.None, Zone)));
        Assert.False(UsagePace.IsUsageReason("10 task sessions are running, the most Deskbar starts at once"));
        Assert.False(UsagePace.IsUsageReason("cold reloads took 9.6% of the window in the last 15 minutes, 10% at most, so the next goes at 16:42"));
    }

    [Fact]
    public void A_queued_line_inside_the_reserve_says_until_the_reset()
    {
        var reserve = UsagePace.Target(Input(Read(90), Reckoned(null, 5)));

        Assert.Equal(PaceMode.Reserve, reserve.Mode);
        // The reset is 14:00 UTC, 18:00 in the test's zone.
        Assert.Equal("usage reserve until the 18:00 reset", UsagePace.QueuedReason(reserve, Maybe.From(Reset), Zone));
        Assert.Equal("usage reserve", UsagePace.QueuedReason(reserve, Maybe<DateTimeOffset>.None, Zone));
    }

    [Fact]
    public void A_queued_line_under_the_week_reserve_names_the_day()
    {
        var week = UsagePace.Target(Input(Read(20, weekPercent: 95), Reckoned(null, 5)));

        Assert.Equal(PaceMode.WeekReserve, week.Mode);
        // Friday 22:00 UTC is Saturday 02:00 in the test's zone.
        Assert.Equal("week reserve until Sat 02:00", UsagePace.QueuedReason(week, Maybe.From(WeekReset), Zone));
    }

    [Fact]
    public void A_queued_line_under_the_alarm_says_until_the_hold_ends()
    {
        var held = UsagePace.Target(Input(Read(20), Reckoned(null, 5), hold: Maybe.From("the usage alarm holds Deskbar's own work (fast-burn)")));

        Assert.Equal("usage alarm until 14:41", UsagePace.QueuedReason(held, Maybe.From(T0.AddMinutes(41)), Zone));
    }

    // Deskbar task 45dfd9b3: the alarm's hold is told apart from the limit's, on a queued line or a carry-on, in today's
    // words or the "usage held" an older build wrote; the reserve, the pace and a session's own words are not the alarm.
    [Theory]
    [InlineData(UsagePace.StartQueuedLine + "usage alarm (reload-storm) until 17:40", true)]
    [InlineData(UsagePace.ResumeQueuedLine + "usage held (reload-storm) until 17:40", true)]
    [InlineData(ReserveStop.CarryOnLine + ", waits: usage alarm (reload-storm) until 17:40", true)]
    [InlineData(UsagePace.StartQueuedLine + "usage reserve until the 14:50 reset", false)]
    [InlineData(UsagePace.ResumeQueuedLine + "usage pace allows 1 session now, 6 at most", false)]
    [InlineData("usage alarm tripped, looking into it", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_the_alarms_own_lines_read_as_held_by_the_alarm(string? line, bool alarm) =>
        Assert.Equal(alarm, UsagePace.HeldByAlarm(line));

    // Task 0a64f87a: the reason after either queued prefix, nothing for another line.
    [Fact]
    public void The_wait_reason_is_the_text_after_either_queued_prefix()
    {
        Assert.Equal("6 task sessions are running", UsagePace.WaitReason(UsagePace.StartQueuedLine + "6 task sessions are running").Value);
        Assert.Equal("machine busy", UsagePace.WaitReason(UsagePace.ResumeQueuedLine + "machine busy").Value);
        Assert.True(UsagePace.WaitReason("Stopped on the usage limit until Thu 06:00").HasNoValue);
    }

    // --- beside the busy machine (Deskbar task c200edf4) ------------------------------------------------------------------

    // A finished task's wrap-up and the deploy checks go on the pace the usage alone gives: the busy machine is set aside.
    [Fact]
    public void Beside_the_busy_machine_the_pace_is_what_the_usage_gives()
    {
        var input = Input(Read(0), settings: Five with { On = false }, busy: "the CPU averaged 91% over the last 2 minutes");
        var busy = UsagePace.Next(Maybe<PaceDecision>.None, input);

        Assert.Equal(0, busy.Pace);
        Assert.Equal(5, UsagePace.BesideBusy(busy, input));
    }

    // The usage still holds it: the watch's hold and the reserve are about the subscription, not the PC.
    [Fact]
    public void Beside_the_busy_machine_the_usage_hold_and_the_reserve_still_give_0()
    {
        var held = Input(Read(0), busy: "busy", hold: "fast burn");
        var reserve = Input(Read(90), busy: "busy");

        Assert.Equal(0, UsagePace.BesideBusy(UsagePace.Next(Maybe<PaceDecision>.None, held), held));
        Assert.Equal(0, UsagePace.BesideBusy(UsagePace.Next(Maybe<PaceDecision>.None, reserve), reserve));
    }

    // Outside a spell it is the pace itself, guards and all.
    [Fact]
    public void Beside_a_calm_machine_the_pace_is_the_pace()
    {
        var input = Input(Read(20), Reckoned(null, 5));
        var pace = UsagePace.Next(Maybe<PaceDecision>.None, input);

        Assert.Equal(pace.Pace, UsagePace.BesideBusy(pace, input));
    }

    static (int, PaceMode) Shape(PaceDecision decision) => (decision.Pace, decision.Mode);
}
