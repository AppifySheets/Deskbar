using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// Dead reckoning between usage readings (step 2 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md;
// UsageReckoning's header): the unit, the rate a window teaches, the estimate, the burn and perBusy, each session's last
// call, and the incremental reader's two additions for it.
public class UsageReckoningTests
{
    static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test+4", TimeSpan.FromHours(4), "test+4", "test+4");

    // 10:00 UTC on 2026-11-29; the window resets at 12:10, so it started at 07:10.
    static readonly DateTimeOffset T0 = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
    static readonly DateTimeOffset Reset = new(2026, 11, 29, 12, 10, 0, TimeSpan.Zero);

    static UsageWindow Reading(int minutes, double percent, string status = "allowed", DateTimeOffset? reset = null) =>
        new(percent / 100, reset ?? Reset, status, T0.AddMinutes(minutes));

    // An Opus 5.5 call that costs exactly `dollars` without cache reads: 1-hour cache writes at $8 a million.
    static UsageCall Spent(int minutes, decimal dollars, string key = "", long read = 0) =>
        new(key.Length > 0 ? key : $"m{minutes}|{dollars}|{Guid.NewGuid()}", T0.AddMinutes(minutes), "claude-opus-5-5",
            0, 0, (long)(dollars / 8m * 1_000_000m), read, 0, false);

    // --- the unit ----------------------------------------------------------------------------------------------------------

    // The meter barely counts cache reads (measured 2026-11-29), so they are left out of the unit but kept in the dollars.
    [Fact]
    public void The_unit_leaves_cache_reads_out()
    {
        var spend = UsageSpend.Of([Spent(0, 1m, read: 1_000_000)]);

        Assert.Equal(1.20m, spend.Dollars);
        Assert.Equal(0.20m, spend.ReadDollars);
        Assert.Equal(1.00m, spend.Units);
        Assert.Equal(125_000, spend.Written);
        Assert.Equal(1_000_000, spend.Read);
    }

    [Fact]
    public void Fast_mode_doubles_the_read_dollars_too()
    {
        var call = Spent(0, 1m, read: 1_000_000) with { Fast = true };

        Assert.Equal(0.40m, ClaudePrices.ReadDollarsOf(call));
        Assert.Equal(2.00m, call.Dollars - ClaudePrices.ReadDollarsOf(call));
    }

    // A fork repeats its parent's lines under the same keys: counted once.
    [Fact]
    public void The_ledger_counts_a_repeated_call_once_and_spans_after_to_up_to()
    {
        var ledger = new UsageLedger([Spent(5, 1m, "a"), Spent(5, 1m, "a"), Spent(10, 2m, "b"), Spent(20, 4m, "c")]);

        Assert.Equal(3, ledger.Count);
        Assert.Equal(3m, ledger.Units(T0, T0.AddMinutes(10)));
        Assert.Equal(6m, ledger.Units(T0.AddMinutes(5), T0.AddMinutes(20)));
    }

    // --- the rate ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_window_teaches_its_rate_over_its_widest_span_of_30_minutes_and_5_points()
    {
        var readings = new[] { Reading(0, 10), Reading(20, 13), Reading(40, 16) };
        var ledger = new UsageLedger([Spent(5, 2m), Spent(25, 2m), Spent(35, 2m), Spent(50, 9m)]);

        var rate = UsageReckoning.Learn(readings, ledger).Value;

        Assert.Equal(1.00m, rate.DollarsPerPoint);
        Assert.Equal("learned over 40 min and 6 points", rate.Source);
    }

    [Theory]
    [InlineData(29, 20)] // too short
    [InlineData(60, 14)] // too few points
    public void A_span_too_short_or_too_flat_teaches_nothing(int minutes, double percent)
    {
        var readings = new[] { Reading(0, 10), Reading(minutes, percent) };

        Assert.True(UsageReckoning.Learn(readings, new UsageLedger([Spent(1, 5m)])).HasNoValue);
    }

    [Fact]
    public void Nothing_spent_on_this_machine_teaches_nothing()
    {
        var readings = new[] { Reading(0, 10), Reading(40, 20) };

        Assert.True(UsageReckoning.Learn(readings, UsageLedger.Empty).HasNoValue);
    }

    // Deskbar-reports #103: the meter rose 4% to 12% over 54 minutes from use this machine could not see while it spent a
    // cent on keep-warm pings. That window would have taught a fraction of a cent a point, and the next $0.70 turn would
    // have reckoned as a hundred points and more. A rate under MinRate is not learned.
    [Fact]
    public void Points_spent_elsewhere_teach_no_rate()
    {
        var readings = new[] { Reading(0, 4), Reading(54, 12) };
        var ledger = new UsageLedger([Spent(5, 0.005m), Spent(30, 0.005m)]);

        Assert.True(UsageReckoning.Learn(readings, ledger).HasNoValue);
        Assert.Equal(UsageReckoning.Start, UsageReckoning.RateFor(readings, ledger, Maybe<ReckoningRate>.None));
    }

    // At the floor the rate still counts: it only refuses a rate far below anything this machine's own work has taught.
    [Fact]
    public void A_rate_at_the_floor_is_still_learned()
    {
        var readings = new[] { Reading(0, 10), Reading(40, 20) };
        var ledger = new UsageLedger([Spent(5, 5m)]);

        Assert.Equal(UsageReckoning.MinRate, UsageReckoning.Learn(readings, ledger).Value.DollarsPerPoint);
    }

    // A state.json from before the floor can hand a too-low rate on as the window before's: the starting rate is used instead.
    [Fact]
    public void A_too_low_rate_from_the_window_before_gives_way_to_the_starting_rate()
    {
        var before = Maybe.From(new ReckoningRate(0.002m, "learned over 54 min and 8 points"));

        Assert.Equal(UsageReckoning.Start, UsageReckoning.RateFor(Maybe<ReckoningRate>.None, before));
    }

    // After a reset, a too-low Carried from a state.json written before the floor must not hide a good Before.
    [Fact]
    public void A_restart_after_the_reset_skips_a_too_low_carried_rate()
    {
        var good = new ReckoningRate(2.88m, "learned over 61 min and 12 points");
        var memory = new ReckoningMemory([Reading(0, 4), Reading(54, 12)], good, new ReckoningRate(0.002m, "learned over 54 min and 8 points"));

        Assert.Equal(good, UsageReckoning.Restore(memory, Reset.AddMinutes(5)).Before.Value);
    }

    // A refused reading reads 100% whatever was spent.
    [Fact]
    public void A_refused_reading_is_left_out_of_the_rate()
    {
        var readings = new[] { Reading(0, 10), Reading(40, 16), Reading(50, 100, "rejected") };
        var ledger = new UsageLedger([Spent(5, 6m), Spent(45, 50m)]);

        Assert.Equal(1.00m, UsageReckoning.Learn(readings, ledger).Value.DollarsPerPoint);
    }

    [Fact]
    public void Without_a_rate_of_its_own_the_window_before_and_then_the_starting_rate_are_used()
    {
        var readings = new[] { Reading(0, 10) };
        var before = new ReckoningRate(2m, "learned over 60 min and 10 points");

        Assert.Equal(new ReckoningRate(2m, "learned in the window before"), UsageReckoning.RateFor(readings, UsageLedger.Empty, before));
        Assert.Equal(UsageReckoning.Start, UsageReckoning.RateFor(readings, UsageLedger.Empty, Maybe<ReckoningRate>.None));
    }

    // --- across a restart (ReckoningMemory, Deskbar task 4ac85cbd) ------------------------------------------------------------

    // On 2026-12-12 a restart at 10:45 lost the readings and the rate, and the alarm priced points at the default $1.18 for
    // half an hour. Kept in state.json, the readings let the first sum after a start learn the window's rate again.
    [Fact]
    public void The_readings_kept_over_a_restart_teach_the_same_rate()
    {
        var readings = new[] { Reading(0, 6), Reading(1, 6), Reading(2, 6), Reading(10, 8), Reading(20, 8), Reading(35, 12), Reading(36, 12) };
        var ledger = new UsageLedger([Spent(5, 7m), Spent(15, 7m), Spent(30, 7m)]);
        var before = new ReckoningRate(3m, "learned over 60 min and 10 points");

        var memory = UsageReckoning.Remember(readings, UsageReckoning.Learn(readings, ledger), before);
        var (restored, rateBefore) = UsageReckoning.Restore(memory, T0.AddMinutes(40));

        // The first of each figure and the latest: the repeats of 6% and 8% go, 12% keeps its first and the latest.
        Assert.Equal([Reading(0, 6), Reading(10, 8), Reading(35, 12), Reading(36, 12)], restored);
        Assert.Equal(UsageReckoning.Learn(readings, ledger), UsageReckoning.Learn(restored, ledger));
        Assert.Equal(3.50m, UsageReckoning.Learn(restored, ledger).Value.DollarsPerPoint);
        Assert.Equal(before, rateBefore.Value);
    }

    // A window that reset while Deskbar was closed cannot be learned again (its calls are past the look-back), so the
    // start takes the rate it would have handed on, and none of its readings.
    [Fact]
    public void A_window_that_reset_while_closed_hands_on_its_rate()
    {
        var learned = new ReckoningRate(3.4m, "learned over 36 min and 6 points");
        var memory = UsageReckoning.Remember([Reading(0, 6), Reading(36, 12)], learned, Maybe<ReckoningRate>.None);

        var (readings, before) = UsageReckoning.Restore(memory, Reset.AddMinutes(1));

        Assert.Empty(readings);
        Assert.Equal(learned, before.Value);
        Assert.Equal(new ReckoningRate(3.4m, "learned in the window before"), UsageReckoning.RateFor(readings, UsageLedger.Empty, before));
    }

    // Deskbar task d93834c0: a switch back to an account starts from the rate it taught, not from the default, and from none
    // of its old readings. An account never seen before still starts with nothing.
    [Fact]
    public void An_account_switched_back_to_starts_from_its_own_rate()
    {
        var manager = new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore());
        Assert.True(manager.Start().IsSuccess);
        var big = new ReckoningRate(4.01m, "learned over 40 min and 9 points");
        var small = new ReckoningRate(2.10m, "learned over 60 min and 12 points");
        manager.NoteUsageAccount("big");
        manager.RecordUsage(new UsageReading(Reading(36, 12), null), UsageReckoning.Remember([Reading(0, 3), Reading(36, 12)], big, Maybe<ReckoningRate>.None));

        manager.ForgetUsage("small", T0.AddMinutes(40), big);
        Assert.Null(manager.State.Usage);
        Assert.Null(manager.State.ReckoningMemory);

        manager.ForgetUsage("big", T0.AddMinutes(80), small);
        var (readings, before) = UsageReckoning.Restore(manager.State.ReckoningMemory, T0.AddMinutes(80));
        Assert.Empty(readings);
        Assert.Equal(big, before.Value);

        // Left again before it taught anything new: what is filed for it stays, and the other one's comes back.
        manager.ForgetUsage("small", T0.AddMinutes(90), Maybe<ReckoningRate>.None);
        Assert.Equal(small, UsageReckoning.Restore(manager.State.ReckoningMemory, T0.AddMinutes(90)).Before.Value);
        Assert.Equal(big, manager.State.UsageAccountRates!["big"]);
    }

    // The reckoning starts an account it knows nothing of at Start; the alarm, whose thresholds were set in Default's points,
    // goes on counting it at Default.
    [Fact]
    public void The_alarm_counts_the_starting_rate_at_the_default()
    {
        Assert.Equal(UsageReckoning.Default, UsageReckoning.Counting(UsageReckoning.Start));
        Assert.Equal(1.90m, UsageReckoning.Counting(UsageReckoning.Start with { Source = "learned over 60 min and 10 points" }).DollarsPerPoint);
    }

    [Fact]
    public void A_state_json_without_the_memory_starts_with_nothing_learned()
    {
        var (readings, before) = UsageReckoning.Restore(null, T0);

        Assert.Empty(readings);
        Assert.True(before.HasNoValue);
    }

    [Fact]
    public void The_memory_survives_state_json()
    {
        var memory = UsageReckoning.Remember([Reading(0, 6), Reading(36, 12)],
            new ReckoningRate(3.4m, "learned over 36 min and 6 points"), new ReckoningRate(3m, "learned over 60 min and 10 points"));
        var folder = Path.Combine(Path.GetTempPath(), "deskbar-reckoning-" + Guid.NewGuid());
        try
        {
            var store = new Deskbar.Core.Persistence.JsonPersistenceStore(folder);
            store.Save(Deskbar.Core.Persistence.AppState.Empty with { ReckoningMemory = memory });

            var loaded = store.Load().Value.ReckoningMemory!;

            Assert.Equal(memory.Readings, loaded.Readings);
            Assert.Equal(memory.Before, loaded.Before);
            Assert.Equal(memory.Carried, loaded.Carried);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    // --- the estimate ------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_estimate_is_the_reading_plus_what_was_spent_since_it()
    {
        var ledger = new UsageLedger([Spent(-5, 50m), Spent(3, 2.36m)]);

        var percent = UsageReckoning.Percent(Reading(0, 20), UsageReckoning.Default, ledger, T0.AddMinutes(5)).Value;

        Assert.Equal(22.0, percent, 6);
    }

    [Fact]
    public void Past_the_reset_the_estimate_is_what_was_spent_since_the_reset()
    {
        var reading = Reading(0, 90, reset: T0.AddMinutes(10));
        var ledger = new UsageLedger([Spent(5, 20m), Spent(15, 1.18m)]);

        Assert.Equal(1.0, UsageReckoning.Percent(reading, UsageReckoning.Default, ledger, T0.AddMinutes(20)).Value, 6);
        Assert.True(UsageReckoning.Percent(null, UsageReckoning.Default, ledger, T0).HasNoValue);
    }

    // A reading from days ago (state.json after a long time away) counts at most a window of spend, not days of it.
    [Fact]
    public void A_reset_long_past_counts_at_most_a_window_back()
    {
        var reading = Reading(0, 90, reset: T0 - TimeSpan.FromDays(3));
        var ledger = new UsageLedger([Spent(-400, 50m), Spent(-100, 1.18m)]);

        Assert.Equal(1.0, UsageReckoning.Percent(reading, UsageReckoning.Default, ledger, T0).Value, 6);
    }

    [Fact]
    public void The_look_back_reaches_the_window_start_or_an_hour_whichever_is_earlier()
    {
        Assert.Equal(Reset - TimeSpan.FromHours(5), UsageReckoning.LookBack(Reading(0, 20), T0));
        // Ten minutes into a window, the burn's hour reaches further back.
        var young = Reading(0, 2, reset: T0.AddHours(4).AddMinutes(50));
        Assert.Equal(T0 - TimeSpan.FromHours(1), UsageReckoning.LookBack(young, T0));
        Assert.Equal(T0 - TimeSpan.FromHours(5), UsageReckoning.LookBack(null, T0));
        // Past its reset the window's start stays the mark for its last hour of use...
        Assert.Equal(T0 - TimeSpan.FromHours(5.5), UsageReckoning.LookBack(Reading(0, 50, reset: T0 - TimeSpan.FromMinutes(30)), T0));
        // ...and a reading from days ago never sends it further back than a window and an hour.
        Assert.Equal(T0 - TimeSpan.FromHours(6), UsageReckoning.LookBack(Reading(0, 50, reset: T0 - TimeSpan.FromDays(3)), T0));
    }

    // --- the burn and perBusy ----------------------------------------------------------------------------------------------

    [Fact]
    public void The_burn_and_per_busy_cover_the_span_the_busy_samples_reach()
    {
        var now = T0.AddMinutes(20);
        var samples = Enumerable.Range(0, 81).Select(i => new BusySample(T0.AddSeconds(15 * i), 2)).ToArray();
        // 2 points in the 20 minutes at the default rate, and one call before the samples, which is left out.
        var ledger = new UsageLedger([Spent(-5, 100m), Spent(10, 2.36m)]);

        var estimate = UsageReckoning.Reckon(now, Reading(0, 20), UsageReckoning.Default, ledger, samples,
            new Dictionary<string, IReadOnlyList<UsageCall>>());

        Assert.Equal(TimeSpan.FromMinutes(20), estimate.BusySpan);
        Assert.Equal(6.0, estimate.BurnPerHour!.Value, 6);
        Assert.Equal(2.0, estimate.AverageBusy!.Value, 6);
        Assert.Equal(3.0, estimate.PerBusy!.Value, 6);
        Assert.Equal(22.0, estimate.Percent!.Value, 6);
    }

    [Fact]
    public void No_burn_before_ten_minutes_of_samples_and_no_per_busy_while_hardly_anything_was_busy()
    {
        var ledger = new UsageLedger([Spent(10, 2.36m)]);
        var none = new Dictionary<string, IReadOnlyList<UsageCall>>();

        var young = UsageReckoning.Reckon(T0.AddMinutes(20), null, UsageReckoning.Default, ledger,
            [new BusySample(T0.AddMinutes(15), 3)], none);
        var quiet = UsageReckoning.Reckon(T0.AddMinutes(20), null, UsageReckoning.Default, ledger,
            [new BusySample(T0, 0), new BusySample(T0.AddMinutes(10), 0)], none);

        Assert.Null(young.BurnPerHour);
        Assert.Null(young.PerBusy);
        Assert.NotNull(quiet.BurnPerHour);
        Assert.Null(quiet.PerBusy);
        Assert.Null(quiet.Percent);
    }

    [Fact]
    public void Busy_samples_older_than_an_hour_go()
    {
        var samples = new[] { new BusySample(T0, 1), new BusySample(T0.AddMinutes(61), 1) };

        Assert.Single(UsageReckoning.Recent(samples, T0.AddMinutes(61)));
    }

    // --- each session's last call ------------------------------------------------------------------------------------------

    [Fact]
    public void The_last_call_keeps_the_lifetime_of_the_last_call_that_wrote()
    {
        var hourWrite = Spent(0, 1m);
        var fiveMinuteWrite = new UsageCall("w5", T0.AddMinutes(1), "claude-opus-5-5", 3, 1_000, 0, 50_000, 10, false);
        var readOnly = new UsageCall("r", T0.AddMinutes(2), "claude-fable-5-2", 4, 0, 0, 300_000, 20, false);

        var last = UsageReckoning.LastCallOf([readOnly, hourWrite, fiveMinuteWrite]).Value;

        Assert.Equal(new SessionLastCall(T0.AddMinutes(2), 300_004, "claude-fable-5-2", TimeSpan.FromMinutes(5)), last);
        Assert.Equal(TimeSpan.FromHours(1), UsageReckoning.LastCallOf([hourWrite, readOnly]).Value.CacheLifetime);
        Assert.Null(UsageReckoning.LastCallOf([readOnly]).Value.CacheLifetime);
        Assert.True(UsageReckoning.LastCallOf([]).HasNoValue);
    }

    // --- the trace line ----------------------------------------------------------------------------------------------------

    [Fact]
    public void The_trace_line_says_what_was_reckoned_before_the_reading_and_every_component_since()
    {
        var earlier = new[] { Reading(0, 20) };
        var reading = Reading(10, 23);
        var ledger = new UsageLedger([Spent(5, 2.36m, read: 1_000_000)]);
        var estimate = UsageReckoning.Reckon(T0.AddMinutes(11), reading, UsageReckoning.Default,
            ledger, [], new Dictionary<string, IReadOnlyList<UsageCall>>());

        var line = UsageReckoning.TraceLine(reading, earlier, Maybe<ReckoningRate>.None, ledger, estimate, Zone);

        Assert.StartsWith("usage reckoning: read 23% at 14:10:00 (resets 16:10, allowed); reckoned 21.2% (off by +1.8)", line);
        Assert.Contains("since 14:00:00 (20%): +3 points", line);
        Assert.Contains("$2.36 without reads ($2.56 with), written 295K, output 0, read 1.0M, input 0", line);
        Assert.Contains("by model claude-opus-5-5 $2.36", line);
        Assert.Contains("rate $1.90 a point (a starting guess, nothing learned yet)", line);
    }

    [Fact]
    public void The_first_reading_of_a_window_has_nothing_to_compare()
    {
        var reading = Reading(0, 3);
        var estimate = UsageReckoning.Reckon(T0, reading, UsageReckoning.Default, UsageLedger.Empty, [],
            new Dictionary<string, IReadOnlyList<UsageCall>>());

        Assert.Contains("first reading of the window", UsageReckoning.TraceLine(reading, [], Maybe<ReckoningRate>.None,
            UsageLedger.Empty, estimate, Zone));
    }

    [Fact]
    public void A_reset_hours_away_is_another_window()
    {
        Assert.True(UsageReckoning.SameWindowAs(Reading(0, 3), Reading(5, 4, reset: Reset.AddSeconds(30))));
        Assert.False(UsageReckoning.SameWindowAs(Reading(0, 3), Reading(5, 4, reset: Reset.AddHours(2))));
    }

    // --- the reader --------------------------------------------------------------------------------------------------------

    // One billed assistant line as Claude Code writes it, all its cache writes on the 1-hour lifetime.
    static string Line(string id, DateTimeOffset at, long written) =>
        "{\"type\":\"assistant\",\"timestamp\":\"" + at.UtcDateTime.ToString("O") + "\",\"requestId\":\"r" + id
        + "\",\"message\":{\"id\":\"m" + id + "\",\"model\":\"claude-opus-5-5\",\"usage\":{\"input_tokens\":1,"
        + "\"cache_creation_input_tokens\":" + written + ",\"cache_read_input_tokens\":0,\"output_tokens\":1,"
        + "\"cache_creation\":{\"ephemeral_1h_input_tokens\":" + written + ",\"ephemeral_5m_input_tokens\":0}}}}";

    [Fact]
    public void Own_calls_leave_subagents_out_and_forgetting_keeps_the_read_position()
    {
        var folder = Directory.CreateTempSubdirectory("deskbar-reckoning-").FullName;
        try
        {
            var transcript = Path.Combine(folder, "s1.jsonl");
            File.WriteAllText(transcript, Line("1", T0, 100) + "\n" + Line("2", T0.AddMinutes(30), 200) + "\n");
            var subagents = Directory.CreateDirectory(Path.Combine(folder, "s1", "subagents")).FullName;
            File.WriteAllText(Path.Combine(subagents, "agent-a.jsonl"), Line("3", T0.AddMinutes(31), 300) + "\n");
            var reader = new UsageReader();

            Assert.Equal(3, reader.CallsOf(transcript).Count);
            Assert.Equal(["m1|r1", "m2|r2"], reader.OwnCallsOf(transcript).Select(call => call.Key));

            reader.ForgetBefore(T0.AddMinutes(10));
            File.AppendAllText(transcript, Line("4", T0.AddMinutes(40), 400) + "\n");

            // The old call is gone and the file is not read again from the start: only the new line joins.
            Assert.Equal(["m2|r2", "m4|r4"], reader.OwnCallsOf(transcript).Select(call => call.Key));
            Assert.Equal(3, reader.CallsOf(transcript).Count);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
