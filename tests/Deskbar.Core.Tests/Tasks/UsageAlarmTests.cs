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
            Assert.Equal([t, t.AddMinutes(10)], reader.TurnStartsOf(transcript));

            File.AppendAllText(transcript, User("p2", t.AddMinutes(11)) + "\n" + User("side", t.AddMinutes(12), sidechain: true) + "\n"
                + User("p3", t.AddMinutes(30)) + "\n");
            Assert.Equal([t, t.AddMinutes(10), t.AddMinutes(30)], reader.TurnStartsOf(transcript));

            // Forgetting before minute 20: p1 goes, p2 (still the turn a call at minute 25 would be in) keeps its start.
            reader.ForgetBefore(t.AddMinutes(20));
            Assert.Equal([t.AddMinutes(10), t.AddMinutes(30)], reader.TurnStartsOf(transcript));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    static string User(string prompt, DateTimeOffset at, bool sidechain = false) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            promptId = prompt, type = "user", isSidechain = sidechain, message = new { role = "user", content = "go" },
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
