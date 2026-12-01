using CSharpFunctionalExtensions;
using Deskbar.Core.Persistence;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// The usage meter (step 1 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md; UsageMeter's header): reading the
// probe's rate_limit_event, keeping the latest of each window, when to read, and the bar's line.
public class UsageMeterTests
{
    // 11:37 local on 2026-11-29 in the tests' own zone (UTC+4, Petre's), the moment the event was measured.
    static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test+4", TimeSpan.FromHours(4), "test+4", "test+4");
    static readonly DateTimeOffset Now = new(2026, 11, 29, 7, 37, 0, TimeSpan.Zero);

    // The measured event's two resets: 16:10 local that day, and Sat 5 Dec 03:00 local.
    static readonly DateTimeOffset FiveHourReset = DateTimeOffset.FromUnixTimeSeconds(1795954200);
    static readonly DateTimeOffset WeekReset = DateTimeOffset.FromUnixTimeSeconds(1796425200);

    static UsageReading Read(double fiveHour = 0.25, double week = 0.04, string status = "allowed") =>
        new(new UsageWindow(fiveHour, FiveHourReset, status, Now), new UsageWindow(week, WeekReset, "allowed", Now));

    // --- parsing ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_measured_event_gives_both_windows()
    {
        var reading = UsageMeter.Parse(UsageLimitSignsTests.StreamAnswer, Now).Value;

        Assert.Equal(new UsageWindow(0.25, FiveHourReset, "allowed", Now), reading.FiveHour);
        Assert.Equal(new UsageWindow(0.04, WeekReset, "allowed", Now), reading.SevenDay);
        Assert.Equal(25, reading.FiveHour!.Percent);
    }

    // A failed run's text carries stdout after the CLI's own words (IClaudeCli), so a refused probe is read too.
    [Fact]
    public void A_failure_text_with_the_event_after_its_own_words_is_read()
    {
        var text = "claude exited with 1: " + UsageLimitSignsTests.StreamAnswer.Split('\n')[2].Replace("0.25", "1.0").Replace("\"allowed\"", "\"rejected\"");

        var reading = UsageMeter.Parse(text, Now).Value;

        Assert.Equal(100, reading.FiveHour!.Percent);
        Assert.False(reading.FiveHour.Allows);
    }

    // The refused event is not measured yet: one with no unifiedWindows still names the window that refused.
    [Fact]
    public void A_refusal_with_no_unified_windows_reads_its_own_window_as_full()
    {
        const string text = """{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":1795954200,"rateLimitType":"five_hour"}}""";

        var reading = UsageMeter.Parse(text, Now).Value;

        Assert.Equal(new UsageWindow(1, FiveHourReset, "rejected", Now), reading.FiveHour);
        Assert.Null(reading.SevenDay);
    }

    // An "allowed" with no unifiedWindows says nothing about how much is used, so it is no reading.
    [Fact]
    public void An_allowed_event_with_no_unified_windows_is_no_reading() =>
        Assert.Equal(Maybe<UsageReading>.None,
            UsageMeter.Parse("""{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":1795954200,"rateLimitType":"five_hour"}}""", Now));

    [Theory]
    [InlineData("")]
    [InlineData("You've hit your limit")]
    [InlineData("""{"type":"result","subtype":"success","is_error":false,"result":"OK"}""")]
    [InlineData("""{"type":"rate_limit_event","rate_limit_info":{"unifiedWindows":{"five_hour":{"status":"allowed"}}}}""")]
    // A reset in milliseconds, or none that could be a time, gives no reading rather than an exception.
    [InlineData("""{"type":"rate_limit_event","rate_limit_info":{"unifiedWindows":{"five_hour":{"utilization":0.5,"resetsAt":1795954200000,"status":"allowed"}}}}""")]
    [InlineData("""{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":-5,"rateLimitType":"five_hour"}}""")]
    public void Output_without_a_readable_window_is_no_reading(string output) =>
        Assert.Equal(Maybe<UsageReading>.None, UsageMeter.Parse(output, Now));

    [Fact]
    public void The_session_id_and_the_event_line_are_found() =>
        Assert.Equal(("6cca6e6d-db0b-457e-9db1-9f841303fc6c", true),
            (UsageMeter.SessionId(UsageLimitSignsTests.StreamAnswer).Value, UsageMeter.EventLine(UsageLimitSignsTests.StreamAnswer).Value.Contains("unifiedWindows")));

    // A reading that names one window keeps the other from the last.
    [Fact]
    public void A_reading_of_one_window_keeps_the_others_last()
    {
        var last = Read();
        var next = new UsageReading(new UsageWindow(1, FiveHourReset, "rejected", Now.AddMinutes(5)), null);

        Assert.Equal(new UsageReading(next.FiveHour, last.SevenDay), UsageMeter.Merge(last, next));
    }

    // state.json keeps the reading as it was, and nothing worked out from it.
    [Fact]
    public void The_reading_survives_state_json()
    {
        var folder = Path.Combine(Path.GetTempPath(), "deskbar-usage-" + Guid.NewGuid());
        try
        {
            var store = new JsonPersistenceStore(folder);
            store.Save(AppState.Empty with { Usage = Read() });

            Assert.Equal(Read(), store.Load().Value.Usage);
            Assert.DoesNotContain("Percent", File.ReadAllText(Path.Combine(folder, "state.json")));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    // --- when it reads ---------------------------------------------------------------------------------------------------

    static Maybe<string> Due(TimeSpan? sinceLast, bool runs = false, bool waits = false, bool limitWait = false, UsageReading? last = null, DateTimeOffset? now = null)
    {
        var at = now ?? Now;
        return UsageMeter.Due(new UsageSchedule(at, sinceLast is { } since ? at - since : Maybe<DateTimeOffset>.None, last, runs, waits, limitWait));
    }

    [Fact]
    public void It_reads_once_when_Deskbar_starts_even_with_nothing_running() =>
        Assert.Equal("Deskbar started", Due(null).Value);

    [Fact]
    public void Nothing_running_nor_waiting_means_no_reading() =>
        Assert.True(Due(TimeSpan.FromHours(3), last: Read(fiveHour: 0.9)).HasNoValue);

    // Every minute, not every 10, since 2026-11-29: the window climbed about a point a minute that afternoon, so a
    // 10-minute gap could hide 10 points even from a low reading (Petre: "just so it doesn't run away", then "read every
    // minute").
    [Theory]
    [InlineData(59, false)]
    [InlineData(60, true)]
    public void Sessions_running_read_every_minute(int seconds, bool due) =>
        Assert.Equal(due, Due(TimeSpan.FromSeconds(seconds), runs: true, last: Read()).HasValue);

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public void Work_waiting_reads_every_three_minutes(int minutes, bool due) =>
        Assert.Equal(due, Due(TimeSpan.FromMinutes(minutes), waits: true, last: Read()).HasValue);

    // Task a7604100 (Petre, 2026-11-29): "every 20 seconds after 85". The window had run from 75% to 99% between two
    // three-minute readings.
    [Theory]
    [InlineData(0.85, 20, false)]   // at 85% exactly only the one-minute running pace applies
    [InlineData(0.86, 19, false)]
    [InlineData(0.86, 20, true)]
    public void Above_eighty_five_percent_it_reads_every_twenty_seconds(double used, int seconds, bool due) =>
        Assert.Equal(due, Due(TimeSpan.FromSeconds(seconds), runs: true, last: Read(fiveHour: used)).HasValue);

    [Fact]
    public void Near_the_limit_names_the_tier_it_read_for() =>
        Assert.Equal("the five-hour window is above 85%", Due(TimeSpan.FromSeconds(20), runs: true, last: Read(fiveHour: 0.9)).Value);

    // A refused window is parsed as 1.0 used with its reset still ahead. It is on the limit, not near it, so no tier
    // applies: during the hold only the one-minute running rule (and the limit-wait probe, the reset rule) read.
    [Theory]
    [InlineData(20, false)]
    [InlineData(59, false)]
    [InlineData(60, true)]   // the one-minute rule for running sessions still applies
    public void A_refused_window_does_not_read_at_the_near_limit_pace(int seconds, bool due) =>
        Assert.Equal(due, Due(TimeSpan.FromSeconds(seconds), runs: true, last: Read(fiveHour: 1.0, status: "rejected")).HasValue);

    // The probe's old job stays: every five minutes while a stopped session waits, whether or not anything runs.
    [Theory]
    [InlineData(4, false)]
    [InlineData(5, true)]
    public void A_limit_stopped_session_reads_every_five_minutes_with_nothing_running(int minutes, bool due) =>
        Assert.Equal(due, Due(TimeSpan.FromMinutes(minutes), limitWait: true).HasValue);

    [Fact]
    public void It_reads_right_after_a_window_resets_while_sessions_run()
    {
        var afterReset = FiveHourReset + UsageMeter.AfterReset;

        Assert.Equal("a window reset", Due(TimeSpan.FromMinutes(2), runs: true, last: Read(), now: afterReset).Value);
        // Once read after the reset, that reset is done with.
        Assert.True(Due(TimeSpan.FromSeconds(30), runs: true, last: Read(), now: afterReset + TimeSpan.FromMinutes(1)).HasNoValue);
        // And with nothing running it waits, so a quiet reading does not start the next window early.
        Assert.True(Due(TimeSpan.FromMinutes(2), last: Read(), now: afterReset).HasNoValue);
    }

    // --- the bar's line --------------------------------------------------------------------------------------------------

    [Fact]
    public void The_line_says_the_five_hour_window_its_reset_and_the_week()
    {
        var line = UsageMeter.Line(Read(fiveHour: 0.44, week: 0.07), Now, Zone).Value;

        Assert.Equal(("5h 44% · 4h33m", "week 7%"), (line.Left, line.Right));
        Assert.Contains("read at 11:37", line.Tip);
        Assert.Contains("Week: 7% used, resets Sat 5 Dec 03:00.", line.Tip);
    }

    // TIME TO THE RESET (task 05fc0803): now is 11:37 and the window resets at 16:10, 4h33m away. Hours and minutes with
    // no space, minutes alone under an hour, and minutes rounded UP so half a minute left reads 1m, never 0m.
    [Theory]
    [InlineData(0, "4h33m")]
    [InlineData(33, "4h0m")]
    [InlineData(120, "2h33m")]
    [InlineData(213, "1h0m")]
    [InlineData(214, "59m")]
    [InlineData(272.5, "1m")]
    public void The_line_says_how_long_until_the_reset(double minutesLater, string left) =>
        Assert.Equal($"5h 44% · {left}",
            UsageMeter.Line(Read(fiveHour: 0.44), Now.AddMinutes(minutesLater), Zone).Value.Left);

    // WHEN THE WINDOW BEGAN (task c99f6e07), in the tooltip since task 05fc0803: the reset at 16:10 means the window
    // began at 11:10. From an hour in the age is hours to one decimal, rounded down, so a minute before the reset it is
    // 4.9h, never 5.0h.
    [Theory]
    [InlineData(0, "27m")]
    [InlineData(33, "1.0h")]
    [InlineData(120, "2.4h")]
    [InlineData(272, "4.9h")]
    public void The_tip_says_when_the_window_began_and_how_long_ago(int minutesLater, string ago) =>
        Assert.Contains($"It began at 11:10, {ago} ago.",
            UsageMeter.Line(Read(fiveHour: 0.44), Now.AddMinutes(minutesLater), Zone).Value.Tip);

    // A clock a little behind the server's could put "now" before the start; the age then reads 0m, not a negative.
    [Fact]
    public void A_clock_behind_the_window_start_reads_zero_minutes() =>
        Assert.Contains("It began at 11:10, 0m ago.",
            UsageMeter.Line(Read(fiveHour: 0.44), Now.AddMinutes(-30), Zone).Value.Tip);

    [Fact]
    public void The_tip_says_when_the_window_began() =>
        Assert.Contains("Five-hour window: 44% used, resets 16:10. It began at 11:10, 27m ago.",
            UsageMeter.Line(Read(fiveHour: 0.44), Now, Zone).Value.Tip);

    [Fact]
    public void A_window_past_its_reset_reads_zero_with_no_reset_time() =>
        Assert.Equal("5h 0%", UsageMeter.Line(Read(), FiveHourReset.AddMinutes(1), Zone).Value.Left);

    [Fact]
    public void A_refused_window_says_how_long_the_limit_holds() =>
        Assert.Equal("5h 100% · limit for 4h33m", UsageMeter.Line(Read(fiveHour: 1, status: "rejected"), Now, Zone).Value.Left);

    // The figure is split from the rest so the bar can colour it alone (THE LINE'S COLOUR, option A).
    [Fact]
    public void The_line_keeps_the_five_hour_figure_apart_from_its_reset()
    {
        var line = UsageMeter.Line(Read(fiveHour: 0.72, week: 0.07), Now, Zone).Value;

        Assert.Equal(("5h 72%", " · 4h33m"), (line.Figure, line.Rest));
        Assert.Equal(UsageLevel.High, line.Level);
    }

    // The level goes by the percent shown, so 69.6% (shown as 70%) is already yellow and 84.4% (84%) is not yet red.
    [Theory]
    [InlineData(0.0, UsageLevel.Calm)]
    [InlineData(0.69, UsageLevel.Calm)]
    [InlineData(0.694, UsageLevel.Calm)]
    [InlineData(0.696, UsageLevel.High)]
    [InlineData(0.70, UsageLevel.High)]
    [InlineData(0.84, UsageLevel.High)]
    [InlineData(0.844, UsageLevel.High)]
    [InlineData(0.85, UsageLevel.Near)]
    [InlineData(0.99, UsageLevel.Near)]
    public void The_five_hour_figure_turns_yellow_from_seventy_and_red_from_eighty_five(double used, UsageLevel level) =>
        Assert.Equal(level, UsageMeter.Line(Read(fiveHour: used), Now, Zone).Value.Level);

    [Fact]
    public void A_refused_window_is_red() =>
        Assert.Equal(UsageLevel.Near, UsageMeter.Line(Read(fiveHour: 1, status: "rejected"), Now, Zone).Value.Level);

    // Past its reset the window shows 0%, and the colour agrees with the number.
    [Fact]
    public void A_window_past_its_reset_is_calm_however_full_it_was() =>
        Assert.Equal(UsageLevel.Calm, UsageMeter.Line(Read(fiveHour: 0.95), FiveHourReset.AddMinutes(1), Zone).Value.Level);

    // THE WEEK'S COLOUR (task dc8d5422): each figure has its own level, so a full week beside a quiet five-hour window is
    // a calm "5h" and a red "week", and the other way round.
    [Fact]
    public void Each_window_sets_its_own_level()
    {
        var weekFull = UsageMeter.Line(Read(fiveHour: 0.10, week: 0.95), Now, Zone).Value;
        var fiveFull = UsageMeter.Line(Read(fiveHour: 0.95, week: 0.10), Now, Zone).Value;

        Assert.Equal((UsageLevel.Calm, UsageLevel.Near), (weekFull.Level, weekFull.WeekLevel));
        Assert.Equal((UsageLevel.Near, UsageLevel.Calm), (fiveFull.Level, fiveFull.WeekLevel));
    }

    // The week by the five hours' rule: the percent shown, yellow from 70, red from 85.
    [Theory]
    [InlineData(0.0, UsageLevel.Calm)]
    [InlineData(0.694, UsageLevel.Calm)]
    [InlineData(0.696, UsageLevel.High)]
    [InlineData(0.844, UsageLevel.High)]
    [InlineData(0.85, UsageLevel.Near)]
    [InlineData(1.0, UsageLevel.Near)]
    public void The_week_figure_turns_yellow_from_seventy_and_red_from_eighty_five(double used, UsageLevel level) =>
        Assert.Equal(level, UsageMeter.Line(Read(week: used), Now, Zone).Value.WeekLevel);

    // Below 70% the week is the bare figure, as before: no countdown spends the bar's width.
    [Fact]
    public void A_calm_week_has_no_countdown()
    {
        var line = UsageMeter.Line(Read(week: 0.69), Now, Zone).Value;

        Assert.Equal(("week 69%", ""), (line.WeekFigure, line.WeekRest));
        Assert.Equal("week 69%", line.Right);
    }

    // Coloured, the week says how long until it resets. Now is 07:37 UTC on 29 Nov and the week resets at 23:00 UTC on
    // 4 Dec, 5d15h23m away; the hours round up, like the five-hour countdown's minutes.
    [Fact]
    public void A_coloured_week_says_how_long_until_it_resets()
    {
        var line = UsageMeter.Line(Read(week: 0.78), Now, Zone).Value;

        Assert.Equal(("week 78%", " · 5d16h"), (line.WeekFigure, line.WeekRest));
        Assert.Equal("week 78% · 5d16h", line.Right);
    }

    // From a day out it is days and hours; under a day it is the five-hour countdown's hours and minutes.
    [Theory]
    [InlineData(24 * 60 + 10, "1d1h")]
    [InlineData(24 * 60, "1d0h")]
    [InlineData(6 * 60 + 12, "6h12m")]
    [InlineData(33, "33m")]
    public void The_week_countdown_is_days_and_hours_then_hours_and_minutes(int minutesLeft, string left) =>
        Assert.Equal($" · {left}", UsageMeter.Line(Read(week: 0.90), WeekReset.AddMinutes(-minutesLeft), Zone).Value.WeekRest);

    // A refused week is red and says how long the limit holds (it said only "· limit" before).
    [Fact]
    public void A_refused_week_is_red_and_says_how_long_the_limit_holds()
    {
        var reading = new UsageReading(new UsageWindow(0.30, FiveHourReset, "allowed", Now), new UsageWindow(1, WeekReset, "rejected", Now));
        var line = UsageMeter.Line(reading, Now, Zone).Value;

        Assert.Equal(("week 100% · limit for 5d16h", UsageLevel.Near), (line.Right, line.WeekLevel));
    }

    // The refused shape is not measured: a refusal that still reports a low share is red and names the limit all the same,
    // on both sides of the line.
    [Fact]
    public void A_refused_window_with_a_low_share_is_still_red_and_names_the_limit()
    {
        var reading = new UsageReading(new UsageWindow(0.40, FiveHourReset, "rejected", Now), new UsageWindow(0.60, WeekReset, "rejected", Now));
        var line = UsageMeter.Line(reading, Now, Zone).Value;

        Assert.Equal((UsageLevel.Near, UsageLevel.Near), (line.Level, line.WeekLevel));
        Assert.Equal(("5h 40% · limit for 4h33m", "week 60% · limit for 5d16h"), (line.Left, line.Right));
    }

    // Seconds short of a day out read "1d0h", never "24h0m".
    [Fact]
    public void The_week_countdown_never_says_twenty_four_hours() =>
        Assert.Equal(" · 1d0h", UsageMeter.Line(Read(week: 0.90), WeekReset.AddSeconds(-(24 * 3600 - 30)), Zone).Value.WeekRest);

    // Past its reset the week shows 0%, calm, with no countdown, whatever it read before.
    [Fact]
    public void A_week_past_its_reset_is_calm_with_no_countdown()
    {
        var line = UsageMeter.Line(Read(week: 0.95), WeekReset.AddMinutes(1), Zone).Value;

        Assert.Equal(("week 0%", UsageLevel.Calm), (line.Right, line.WeekLevel));
    }

    [Fact]
    public void No_reading_means_no_line() =>
        Assert.True(UsageMeter.Line(null, Now, Zone).HasNoValue);

    [Fact]
    public void The_pipe_summary_is_the_line_with_its_age() =>
        Assert.Equal("5h 44% · 4h29m · week 7% (read 4 min ago)",
            UsageMeter.Summary(Read(fiveHour: 0.44, week: 0.07), Now.AddMinutes(4), Zone));
}
