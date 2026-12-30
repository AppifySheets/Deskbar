using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The usage alarm (UsageAlarm; section 2 of docs/superpowers/specs/2026-11-29-usage-watch-design.md). The main fixture is
// shaped like the morning of 2026-11-29 that started the design: eight sessions resumed by the keeper a few minutes after
// the window reset, each reloading a 400K-token conversation at the 1-hour write price and then doing two calls of nothing.
// It must trip fast burn, reload storm and empty wakes, and must not trip runaway: no one session was the problem.
//
// Prices are Opus 5.5's ($8 per million 1-hour cache writes, $0.20 per million reads), and the rate is the reckoning's
// default 1.18 dollars without cache reads a point, so a 400K reload is $3.20 of units, 2.71 points.
public sealed class UsageAlarmTests
{
    static readonly DateTimeOffset WindowStart = new(2026, 11, 29, 5, 58, 55, TimeSpan.Zero);
    static readonly DateTimeOffset At = WindowStart.AddMinutes(12);
    static readonly ReckoningRate Rate = new(1.18m, "default");
    const string Opus = "claude-opus-5-5";

    static UsageCall Call(string key, DateTimeOffset at, long written1h = 0, long read = 0) =>
        new(key, at, Opus, 0, 0, written1h, read, 0, false);

    // A wake: a reload of `reload` tokens, then `rest` calls reading it back, a minute apart, all of the one cause.
    static IEnumerable<DigestCall> Wake(string session, string cause, DateTimeOffset at, long reload, int rest) =>
        new[] { new DigestCall(session, Call(session + "-0", at, written1h: reload), cause, Maybe.From(at)) }
            .Concat(Enumerable.Range(1, rest).Select(i =>
                new DigestCall(session, Call($"{session}-{i}", at.AddMinutes(i), read: reload), cause, Maybe.From(at))));

    static AlarmInput Input(IEnumerable<DigestCall> calls, params UsageWindow[] readings)
    {
        var list = calls.ToList();
        return new(At, Rate, new UsageLedger(list.Select(c => c.Call)), list, readings);
    }

    // The morning: eight limit resumes half a minute apart from three minutes after the reset, 400K each and two reads.
    static IReadOnlyList<DigestCall> Morning() =>
        Enumerable.Range(0, 8)
            .SelectMany(i => Wake($"ls{i}", "limit-resume", WindowStart.AddMinutes(3).AddSeconds(30 * i), 400_000, 2))
            .ToList();

    static AlarmCheck Of(IReadOnlyList<AlarmCheck> checks, UsageSignal signal) => checks.Single(c => c.Signal == signal);

    [Fact]
    public void The_morning_trips_fast_burn_reload_storm_and_empty_wakes_but_not_runaway()
    {
        var checks = UsageAlarm.Check(Input(Morning()), null);

        Assert.Equal(
            [UsageSignal.FastBurn, UsageSignal.ReloadStorm, UsageSignal.EmptyWakes],
            checks.Where(c => c.Tripped).Select(c => c.Signal));
        // 8 reloads of $3.20 and 16 reads of $0.08 each: the reads are no units, so 25.60 / 1.18 points.
        Assert.Equal(25.60 / 1.18, Of(checks, UsageSignal.FastBurn).Value, 3);
        Assert.Equal(8, Of(checks, UsageSignal.ReloadStorm).Value);
        Assert.Equal(8, Of(checks, UsageSignal.EmptyWakes).Value);
        Assert.Equal(3.20 / 1.18, Of(checks, UsageSignal.Runaway).Value, 3);
    }

    // A figure at the default rate can be several times off (Deskbar task 4ac85cbd), so its words say so; at a learned
    // rate they do not.
    [Fact]
    public void A_burn_priced_at_the_default_rate_says_so()
    {
        var atDefault = UsageAlarm.Check(Input(Morning()) with { Rate = UsageReckoning.Default }, null);
        var learned = UsageAlarm.Check(Input(Morning()) with { Rate = new ReckoningRate(3.4m, "learned over 36 min and 6 points") }, null);

        Assert.Equal("21.7 points in 15 minutes, at the default rate", Of(atDefault, UsageSignal.FastBurn).Summary);
        Assert.EndsWith(", at the default rate", Of(atDefault, UsageSignal.Runaway).Summary);
        Assert.Equal("7.5 points in 15 minutes", Of(learned, UsageSignal.FastBurn).Summary);
    }

    [Fact]
    public void One_session_spending_six_points_in_fifteen_minutes_is_a_runaway()
    {
        // Three reloads in one session within the quarter hour: 9.60 / 1.18 = 8.1 points.
        var calls = Enumerable.Range(0, 3)
            .Select(i => new DigestCall("big", Call($"big-{i}", At.AddMinutes(-10 + i * 3), written1h: 400_000), WakeLedger.Typed,
                Maybe<DateTimeOffset>.None))
            .ToList();

        var runaway = Of(UsageAlarm.Check(Input(calls), null), UsageSignal.Runaway);

        Assert.True(runaway.Tripped);
        Assert.Contains("big", runaway.Summary);
    }

    // Deskbar-reports #188: one typed prompt into a session idle for hours reloads its whole context once. That is no
    // runaway, at any size; what the turn spends after it still counts, and so does a second reload.
    [Fact]
    public void One_cold_resume_the_user_typed_is_no_runaway_but_what_follows_it_counts()
    {
        DigestCall Typed(string key, int minutesAgo, long written, long read = 0) =>
            new("cold", Call(key, At.AddMinutes(-minutesAgo), written, read), WakeLedger.Typed, Maybe<DateTimeOffset>.None);
        AlarmCheck Runaway(params DigestCall[] calls) => Of(UsageAlarm.Check(Input(calls), null), UsageSignal.Runaway);

        var resumed = Runaway(Typed("r", 5, 1_000_000), Typed("next", 4, 59_000, 1_000_000));
        Assert.False(resumed.Tripped);
        // 59K at $8 a million is $0.472, 0.4 of a point.
        Assert.Equal("one session spent 0.4 points in 15 minutes (cold), besides one cold reload of 1000K tokens in a turn you started, not counted",
            resumed.Summary);

        // A compaction started beside the reload that came back first (Deskbar task ee8fa37d): its session was idle all the same.
        var compaction = Typed("compaction", 6, 0, 320_000);
        Assert.False(Runaway(compaction with { Call = compaction.Call with { Compaction = true } }, Typed("r", 5, 1_000_000)).Tripped);

        // The turn goes on to write 900K in warm calls: $7.20, 6.1 points.
        Assert.True(Runaway([Typed("r", 9, 400_000), .. Enumerable.Range(0, 9).Select(i => Typed($"w{i}", 8 - i / 2, 100_000, 400_000))]).Tripped);
        // A big file read into a small session at work is no resume: it made a call two minutes before.
        Assert.True(Runaway(Typed("small", 7, 40_000), Typed("file", 5, 1_000_000, 40_000)).Tripped);
        // Two cold reloads both count, and so does one in a turn Deskbar woke.
        Assert.True(Runaway(Typed("r1", 9, 500_000), Typed("r2", 3, 500_000)).Tripped);
        Assert.True(Runaway(Typed("r", 5, 1_000_000) with { Cause = "queued-start" }).Tripped);
    }

    // Report #188: the rate can come from the window before and be far off this one's, so the words say so, and the trip
    // carries it for the digest and the audit to count at.
    [Fact]
    public void A_burn_at_the_rate_of_the_window_before_says_so_and_its_trip_carries_the_rate()
    {
        var before = UsageReckoning.RateFor(Maybe<ReckoningRate>.None, Maybe.From(new ReckoningRate(2.1m, "learned over 40 min and 9 points")));
        var burn = Of(UsageAlarm.Check(Input(Morning()) with { Rate = before }, null), UsageSignal.FastBurn);

        Assert.EndsWith(", at the rate of the window before", burn.Summary);
        var trip = UsageAlarm.TripOf(burn, At);
        Assert.Equal(before, trip.Rate);
        Assert.EndsWith(" Counted at $2.10 a point (learned in the window before).", UsageInvestigations.FurtherTrip(trip, TimeZoneInfo.Utc));
    }

    // Only a figure in points names a points rate: early limit shows the meter's reading, reload storm counts calls.
    [Theory]
    [InlineData("runaway", true)]
    [InlineData("early-limit", false)]
    [InlineData("reload-storm", false)]
    public void A_further_trip_names_its_rate_only_for_points(string signal, bool named) =>
        Assert.Equal(named, UsageInvestigations.FurtherTrip(new UsageTrip(At, signal, "figure", Rate), TimeZoneInfo.Utc).Contains("Counted at"));

    // Report #201: a rate under the default counts another computer's points against this one's dollars, so the alarm
    // counts at the default and says so; a rate above it is this window's own and stays.
    [Fact]
    public void A_rate_under_the_default_is_raised_to_it()
    {
        AlarmCheck Burn(decimal rate) =>
            Of(UsageAlarm.Check(Input(Morning()) with { Rate = new(rate, "learned over 180 min and 85 points") }, null), UsageSignal.FastBurn);

        Assert.Equal("21.7 points in 15 minutes, at the default rate", Burn(0.51m).Summary);
        Assert.Equal(UsageReckoning.Floored, Burn(0.51m).Rate!.Source);
        Assert.Equal(25.60 / 3, Burn(3m).Value, 3);
    }

    // A session whose transcripts sit in two project folders lists each call twice; it spent them once.
    [Fact]
    public void A_call_listed_twice_counts_once()
    {
        DigestCall[] calls = [.. Wake("twice", "limit-resume", At.AddMinutes(-10), 400_000, 2), .. Wake("twice", "limit-resume", At.AddMinutes(-9), 100_000, 0)];
        DigestCall[] once = [.. calls.DistinctBy(c => c.Call.Key)];
        AlarmCheck Check(UsageSignal signal, DigestCall[] list) => Of(UsageAlarm.Check(Input(list), null), signal);

        Assert.Equal(Check(UsageSignal.Runaway, once).Value, Check(UsageSignal.Runaway, [.. once, .. once]).Value);
        Assert.Equal(Check(UsageSignal.EmptyWakes, once).Summary, Check(UsageSignal.EmptyWakes, [.. once, .. once]).Summary);
    }

    // Deskbar task 45dfd9b3: the storm holds only Deskbar's own roads, so it counts only reloads in turns Deskbar woke.
    // On 2026-12-12 five reloads in sessions Petre typed into held three queued tasks at 56% of the window.
    [Fact]
    public void Reloads_in_turns_the_user_started_do_not_make_a_storm()
    {
        var yours = Enumerable.Range(0, 6)
            .SelectMany(i => Wake($"t{i}", i % 2 == 0 ? WakeLedger.Typed : "user-comment", At.AddMinutes(-5).AddSeconds(20 * i), 400_000, 1))
            .Select(c => c with { WokenAt = Maybe<DateTimeOffset>.None })
            .ToList();
        var own = Wake("q1", "queued-start", At.AddMinutes(-4), 400_000, 1).ToList();

        var storm = Of(UsageAlarm.Check(Input(yours.Concat(own)), null), UsageSignal.ReloadStorm);

        Assert.False(storm.Tripped);
        Assert.Equal(1, storm.Value);
        Assert.Equal("1 cold reloads of 100K tokens or more in 10 minutes from Deskbar's own wakes (6 more from turns you started, not counted)",
            storm.Summary);
    }

    // Deskbar task 55a27e9a, the same 17:09 storm read call by call: four of the five reloads were subagents resumed by
    // their parents after a review, the fifth the first call after an auto-compaction. Even in turns Deskbar woke, those
    // are expected rewrites (AlarmInput.Rewrites), so they are named but not counted; a real cold reload still is.
    [Fact]
    public void Subagent_resumes_and_compaction_writes_do_not_make_a_storm()
    {
        var expected = new[] { ("a91-1", 143_000L), ("a41", 167_000L), ("a71", 267_000L), ("6cf-main", 114_000L), ("a91-2", 163_000L) }
            .Select((r, i) => new DigestCall("s" + i, Call(r.Item1, At.AddMinutes(-9).AddMinutes(i * 2), written1h: r.Item2),
                "queued-start", Maybe.From(At.AddMinutes(-10))))
            .ToList();
        var cold = Wake("q1", "queued-start", At.AddMinutes(-4), 400_000, 1).ToList();
        var input = Input(expected.Concat(cold)) with { Rewrites = expected.Select(c => c.Call.Key).ToHashSet() };

        var storm = Of(UsageAlarm.Check(input, null), UsageSignal.ReloadStorm);

        Assert.False(storm.Tripped);
        Assert.Equal(1, storm.Value);
        Assert.Equal("1 cold reloads of 100K tokens or more in 10 minutes from Deskbar's own wakes "
            + "(5 subagent or compaction writes, not counted)", storm.Summary);
        // Without the rewrites named, the same calls trip it, as they did that day.
        Assert.True(Of(UsageAlarm.Check(Input(expected.Concat(cold)), null), UsageSignal.ReloadStorm).Tripped);
    }

    // The first billed call after each compact_boundary is the compaction's own write; a boundary whose call comes in a
    // later read carries over, a call that repeats over several lines (one per content block) counts once, and a user line
    // that only quotes the word is no boundary.
    [Fact]
    public void The_first_call_after_each_compaction_is_found_across_reads()
    {
        var t = WindowStart;
        var quoted = System.Text.Json.JsonSerializer.Serialize(new { type = "user", message = new { content = "\"subtype\":\"compact_boundary\"" } });

        var first = ClaudeUsage.FirstCallsAfterCompaction(
            [Assistant("m0", t, 50_000), quoted, Assistant("m1", t.AddMinutes(1), 1_000), Boundary(t.AddMinutes(2)), User("p", t.AddMinutes(2))],
            pending: false);
        var second = ClaudeUsage.FirstCallsAfterCompaction(
            [Assistant("m2", t.AddMinutes(3), 114_000), Assistant("m2", t.AddMinutes(3), 114_000), Assistant("m3", t.AddMinutes(4), 3_000),
                Boundary(t.AddMinutes(5)), Assistant("m4", t.AddMinutes(6), 90_000)],
            first.Pending);

        Assert.Empty(first.Keys);
        Assert.True(first.Pending);
        Assert.Equal(["m2|rm2", "m4|rm4"], second.Keys);
        Assert.False(second.Pending);
    }

    // The reader names a session's rewrites as its files grow: every call in a subagent's file, and the first call after
    // a compaction in the transcript, even when the boundary and its call arrive in different reads.
    [Fact]
    public void The_reader_names_subagent_calls_and_the_write_after_a_compaction()
    {
        var folder = Directory.CreateTempSubdirectory("deskbar-alarm-").FullName;
        try
        {
            var t = WindowStart;
            var transcript = Path.Combine(folder, "s1.jsonl");
            Directory.CreateDirectory(Path.Combine(folder, "s1", "subagents"));
            File.WriteAllText(Path.Combine(folder, "s1", "subagents", "agent-a1.jsonl"), Assistant("sub", t.AddMinutes(5), 160_000) + "\n");
            File.WriteAllText(transcript, Assistant("m1", t, 200_000) + "\n" + Boundary(t.AddMinutes(2)) + "\n");
            var reader = new UsageReader();

            Assert.Equal(["sub|rsub"], reader.RewritesOf(transcript).Order());

            File.AppendAllText(transcript, Assistant("m2", t.AddMinutes(3), 114_000) + "\n" + Assistant("m3", t.AddMinutes(4), 120_000) + "\n");
            Assert.Equal(["m2|rm2", "sub|rsub"], reader.RewritesOf(transcript).Order());

            // Forgetting the hours before the compaction's call lets its key go with it.
            reader.ForgetBefore(t.AddMinutes(3).AddSeconds(30));
            Assert.Equal(["sub|rsub"], reader.RewritesOf(transcript).Order());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    static string Assistant(string id, DateTimeOffset at, long written1h) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "assistant", timestamp = at.UtcDateTime.ToString("O"), requestId = "r" + id,
            message = new
            {
                id, model = Opus, role = "assistant",
                usage = new
                {
                    input_tokens = 1, cache_creation_input_tokens = written1h, cache_read_input_tokens = 0, output_tokens = 10,
                    cache_creation = new { ephemeral_1h_input_tokens = written1h, ephemeral_5m_input_tokens = 0 },
                },
            },
        });

    static string Boundary(DateTimeOffset at) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "system", subtype = "compact_boundary", content = "Conversation compacted", timestamp = at.UtcDateTime.ToString("O"),
            compactMetadata = new { trigger = "auto", preTokens = 367_926, postTokens = 57_479 },
        });

    [Fact]
    public void A_reload_older_than_ten_minutes_is_out_of_the_storm()
    {
        var calls = Morning().Select(c => c with { Call = c.Call with { At = c.Call.At.AddMinutes(-9) } }).ToList();

        Assert.Equal(0, Of(UsageAlarm.Check(Input(calls), null), UsageSignal.ReloadStorm).Value);
    }

    [Fact]
    public void A_wake_that_went_on_working_or_was_the_users_own_is_not_empty()
    {
        var calls = new[]
            {
                // Ten calls after its reload: it worked.
                Wake("st1", "stall-ask", WindowStart.AddMinutes(3), 400_000, 10),
                // Petre's own resume: not Deskbar's waste.
                Wake("u1", "user-open", WindowStart.AddMinutes(3), 400_000, 1),
                // Its last call a minute ago: it may still be working.
                Wake("fresh", "limit-resume", At.AddMinutes(-1), 400_000, 0),
                // Cheap: under a point.
                Wake("small", "limit-resume", WindowStart.AddMinutes(3), 10_000, 1),
                // Woken 40 minutes ago: out of the half hour.
                Wake("early", "limit-resume", At.AddMinutes(-40), 400_000, 1),
            }
            .SelectMany(w => w)
            .ToList();

        Assert.Empty(UsageAlarm.EmptyWakesOf(Input(calls)));
    }

    [Fact]
    public void A_reading_of_ninety_five_percent_with_hours_left_is_an_early_limit_and_one_near_the_reset_is_not()
    {
        var early = new UsageWindow(0.96, WindowStart.AddHours(5), "allowed", At);
        var late = new UsageWindow(0.96, At.AddMinutes(60), "allowed", At);
        var refused = new UsageWindow(0.80, WindowStart.AddHours(5), "rejected", At);

        Assert.True(Of(UsageAlarm.Check(Input([], early), null), UsageSignal.EarlyLimit).Tripped);
        Assert.False(Of(UsageAlarm.Check(Input([], late), null), UsageSignal.EarlyLimit).Tripped);
        var refusal = Of(UsageAlarm.Check(Input([], refused), null), UsageSignal.EarlyLimit);
        Assert.True(refusal.Tripped);
        Assert.Contains("refused", refusal.Summary);
    }

    [Fact]
    public void A_rise_this_machine_does_not_explain_is_spent_elsewhere()
    {
        var resets = WindowStart.AddHours(5);
        var from = new UsageWindow(0.10, resets, "allowed", WindowStart.AddMinutes(4));
        var to = new UsageWindow(0.30, resets, "allowed", At);
        // One 400K reload between the readings explains 2.7 of the 20 points.
        var calls = Wake("ls0", "limit-resume", WindowStart.AddMinutes(6), 400_000, 0).ToList();

        var check = Of(UsageAlarm.Check(Input(calls, to, from), null), UsageSignal.SpentElsewhere);

        Assert.Equal(20 - 3.20 / 1.18, check.Value, 3);
        Assert.True(check.Tripped);
    }

    [Fact]
    public void Readings_of_two_windows_are_not_compared()
    {
        var before = new UsageWindow(0.90, WindowStart, "allowed", WindowStart.AddMinutes(-5));
        var after = new UsageWindow(0.30, WindowStart.AddHours(5), "allowed", At);

        Assert.Equal(0, Of(UsageAlarm.Check(Input([], before, after), null), UsageSignal.SpentElsewhere).Value);
    }

    [Fact]
    public void A_signal_set_off_never_trips_and_a_set_threshold_replaces_the_default()
    {
        var settings = UsageAlarm.Set(null, "fast-burn", "off").Value;
        settings = UsageAlarm.Set(settings, "reload-storm", "20").Value;

        var checks = UsageAlarm.Check(Input(Morning()), settings);

        Assert.False(Of(checks, UsageSignal.FastBurn).Tripped);
        Assert.Null(Of(checks, UsageSignal.FastBurn).Threshold);
        Assert.False(Of(checks, UsageSignal.ReloadStorm).Tripped);
        Assert.Equal(20, Of(checks, UsageSignal.ReloadStorm).Threshold);
        Assert.Equal(15, UsageAlarm.Threshold(UsageAlarm.Set(settings, "fast-burn", "default").Value, UsageSignal.FastBurn));
    }

    [Theory]
    [InlineData("nonsense", "5")]
    [InlineData("fast-burn", "zero")]
    [InlineData("fast-burn", "0")]
    [InlineData("early-limit", "120")]
    public void A_wrong_signal_or_value_is_refused(string signal, string value) =>
        Assert.True(UsageAlarm.Set(null, signal, value).IsFailure);

    [Fact]
    public void A_signal_trips_once_while_it_stays_tripped_and_again_after_it_clears()
    {
        var tripped = UsageAlarm.Check(Input(Morning()), null);
        var calm = UsageAlarm.Check(Input([]), null);

        var first = UsageAlarm.Step(new HashSet<UsageSignal>(), tripped, At);
        var second = UsageAlarm.Step(first.Tripped, tripped, At.AddSeconds(30));
        var cleared = UsageAlarm.Step(second.Tripped, calm, At.AddMinutes(1));
        var again = UsageAlarm.Step(cleared.Tripped, tripped, At.AddMinutes(2));

        Assert.Equal(["fast-burn", "reload-storm", "empty-wakes"], first.Trips.Select(t => t.Signal));
        Assert.Empty(second.Trips);
        Assert.Empty(cleared.Tripped);
        Assert.Equal(3, again.Trips.Count);
        Assert.All(first.Trips, trip => Assert.Equal(At, trip.At));
    }

    // The reader keeps each transcript's prompts as it grows, so the alarm can tie calls to wakes every 30 seconds without
    // reading whole transcripts again: a prompt whose lines were cut across two reads starts at its first line, a
    // subagent's lines are no turns, and forgetting the old hours keeps the start of the turn still running.
    [Fact]
    public void The_reader_keeps_turn_starts_across_reads_and_forgetting()
    {
        var folder = Directory.CreateTempSubdirectory("deskbar-alarm-").FullName;
        try
        {
            var transcript = Path.Combine(folder, "s1.jsonl");
            var t = WindowStart;
            File.WriteAllText(transcript, User("p1", t) + "\n" + User("p2", t.AddMinutes(10)) + "\n");
            var reader = new UsageReader();
            Assert.Equal([t, t.AddMinutes(10)], ClaudeTurns.StartsOf(reader.PromptsOf(transcript)));

            File.AppendAllText(transcript, User("p2", t.AddMinutes(11)) + "\n" + User("side", t.AddMinutes(12), sidechain: true) + "\n"
                + User("p3", t.AddMinutes(30)) + "\n");
            Assert.Equal([t, t.AddMinutes(10), t.AddMinutes(30)], ClaudeTurns.StartsOf(reader.PromptsOf(transcript)));

            // Forgetting before minute 20: p1 goes, p2 (still the turn a call at minute 25 would be in) keeps its start.
            reader.ForgetBefore(t.AddMinutes(20));
            Assert.Equal([t.AddMinutes(10), t.AddMinutes(30)], ClaudeTurns.StartsOf(reader.PromptsOf(transcript)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // Report #213: the alarm charges a helper's calls to the turn that started it, as the digest does, though it reads the
    // helper's file in pieces. A tool result read later, stamped with the turn the session is in by then, is no new launch,
    // and forgetting the old hours keeps the launch of a helper that may still be calling.
    [Fact]
    public void The_reader_keeps_a_helpers_launch_across_reads_and_forgetting()
    {
        var folder = Directory.CreateTempSubdirectory("deskbar-alarm-").FullName;
        try
        {
            var transcript = Path.Combine(folder, "s1.jsonl");
            var helper = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "s1", SubagentFiles.Folder)).FullName, "agent-h1.jsonl");
            var t = WindowStart;
            File.WriteAllText(transcript, User("p1", t) + "\n" + User("p2", t.AddMinutes(10)) + "\n");
            File.WriteAllText(helper, User("p1", t.AddMinutes(1), sidechain: true, helper: "h1") + "\n");
            var reader = new UsageReader();
            HelperLaunch[] launched = [new("h1", "p1", t.AddMinutes(1))];
            Assert.Equal(launched, reader.LaunchesOf(transcript));

            File.AppendAllText(helper, User("p2", t.AddMinutes(12), sidechain: true, helper: "h1") + "\n");
            Assert.Equal(launched, reader.LaunchesOf(transcript));

            reader.ForgetBefore(t.AddMinutes(20));
            Assert.Equal(launched, reader.LaunchesOf(transcript));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // The reader forgets old prompts after every sum, so a hand-back can be the oldest turn it still knows, the turn that
    // started its helper gone. The alarm runs this every 30 seconds on the UI thread: it must find the cause by the launch's
    // time, never throw (found in the review of report #213's fix).
    [Fact]
    public void A_hand_back_whose_starting_turn_is_forgotten_still_has_its_cause()
    {
        var t = WindowStart;
        TurnPrompt[] prompts = [new("back", t.AddMinutes(20), From: "h1"), new("typed", t.AddMinutes(40))];
        UsageCall Call(string key, int minutes, string? helper = null) =>
            new(key, t.AddMinutes(minutes), "claude-opus-5-5", 0, 0, 1_000, 0, 0, false, Helper: helper);
        WakeEntry[] entries = [new(t.AddSeconds(-1), "s1", Maybe<Guid>.None, WakeReason.UserComment)];

        var calls = UsageDigest.Attributed("s1", [Call("m1", 21), Call("h1-1", 22, "h1"), Call("m2", 41)], prompts,
            [new HelperLaunch("h1", "forgotten", t.AddMinutes(1))], entries);

        Assert.Equal(["user-comment", "user-comment", "typed"], calls.Select(c => c.Cause));
    }

    // A hand-back with no origin of its own names its helper only in its text, on the line after a reminder.
    [Fact]
    public void A_hand_back_is_known_by_its_text_when_no_line_has_an_origin()
    {
        var t = WindowStart;
        string Line(string content) => System.Text.Json.JsonSerializer.Serialize(new
        {
            promptId = "back", type = "user", isSidechain = false, message = new { role = "user", content }, timestamp = t.AddMinutes(20).UtcDateTime.ToString("O"),
        });
        var prompts = ClaudeTurns.PromptsOf([User("p1", t), Line("<system-reminder>x</system-reminder>"),
            Line("Another Claude session sent a message:\n<agent-message from=\"h1\">\n[Subagent hand-back] done")]);

        var helpers = ClaudeTurns.HelpersOf(prompts, [new HelperLaunch("h1", "p1", t.AddMinutes(1))]);

        Assert.Equal(new Dictionary<DateTimeOffset, DateTimeOffset> { [t.AddMinutes(20)] = t }, helpers.HandBacks);
    }

    static string User(string prompt, DateTimeOffset at, bool sidechain = false, string? helper = null) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            promptId = prompt, type = "user", isSidechain = sidechain, agentId = helper, message = new { role = "user", content = "go" },
            timestamp = at.UtcDateTime.ToString("O"),
        });

    [Fact]
    public void Every_signal_has_a_pipe_name_that_reads_back()
    {
        Assert.All(UsageAlarm.All, signal => Assert.Equal(signal, UsageAlarm.Named(UsageAlarm.Name(signal)).Value));
        Assert.Equal(UsageSignal.SpentElsewhere, UsageAlarm.Named(" Spent-Elsewhere ").Value);
        Assert.True(UsageAlarm.Named("hold").HasNoValue);
    }

    [Fact]
    public void The_description_and_trace_line_name_the_threshold_and_what_tripped()
    {
        var checks = UsageAlarm.Check(Input(Morning()), UsageAlarm.Set(null, "runaway", "off").Value);
        var trips = UsageAlarm.Step(new HashSet<UsageSignal>(), checks, At).Trips;

        Assert.Equal("fast-burn: 21.7 points in 15 minutes (trips at 15, TRIPPED)", UsageAlarm.Describe(checks[0]));
        Assert.EndsWith("(off)", UsageAlarm.Describe(Of(checks, UsageSignal.Runaway)));
        Assert.StartsWith("usage alarm: tripped fast-burn, reload-storm, empty-wakes; fast-burn 21.7!;", UsageAlarm.TraceLine(checks, trips));
    }
}
