using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The usage digest (UsageDigest; section 4 of docs/superpowers/specs/2026-11-29-usage-watch-design.md), on a fixture shaped
// like the morning of 2026-11-29 that started the design: a window that began at 05:58:55 UTC, limit resumes reloading
// whole conversations at the 1-hour write price and doing almost nothing after, a stall ask that went on to work, and the
// user's own typing. Prices are Opus 5.5's: $8 per million 1-hour cache writes, $0.20 per million cache reads.
public sealed class UsageDigestTests
{
    static readonly DateTimeOffset WindowStart = new(2026, 11, 29, 5, 58, 55, TimeSpan.Zero);
    static readonly DateTimeOffset Trip = WindowStart.AddMinutes(18);
    static readonly Guid Task = Guid.Parse("a7604100-0000-0000-0000-000000000001");
    const string Opus = "claude-opus-5-5";

    static UsageCall Call(string key, DateTimeOffset at, long written1h = 0, long read = 0) =>
        new(key, at, Opus, 0, 0, written1h, read, 0, false);

    // A wake of Deskbar's: a reload of `reload` tokens, then `rest` calls reading it back, a minute apart.
    static IEnumerable<DigestCall> Wake(string session, string cause, DateTimeOffset at, long reload, int rest) =>
        new[] { new DigestCall(session, Call(session + "-0", at, written1h: reload), cause, Maybe.From(at)) }
            .Concat(Enumerable.Range(1, rest).Select(i =>
                new DigestCall(session, Call($"{session}-{i}", at.AddMinutes(i), read: reload), cause, Maybe.From(at))));

    // The morning: four limit resumes at the window's start, 400K each and two reads ($3.36 each, an empty wake); a stall
    // ask at 06:05 that reloads 200K and works on for ten calls ($2.00, not empty); five typed calls ($0.25); a call before
    // the burst that only the window's line counts.
    static DigestInput Morning(Maybe<decimal> k, UsageWindow? window = null) =>
        new(Trip, WindowStart,
            window ?? new UsageWindow(0.10, WindowStart.AddHours(5), "allowed", Trip),
            k,
            [new UsageTrip(Trip, "fast-burn", "18 points in 15 minutes")],
            [
                new DigestSession("ls1", "a7604100 \"Find what used 64%\"", @"C:\Users\x\.claude\projects\p\ls1.jsonl"),
                new DigestSession("u1", "manager", @"C:\Users\x\.claude\projects\m\u1.jsonl"),
            ],
            [
                .. new[] { "ls1", "ls2", "ls3", "ls4" }.SelectMany(s => Wake(s, "limit-resume", WindowStart.AddSeconds(65), 400_000, 2)),
                .. Wake("st1", "stall-ask", WindowStart.AddMinutes(6), 200_000, 10),
                .. Enumerable.Range(0, 5).Select(i =>
                    new DigestCall("u1", new UsageCall($"u1-{i}", WindowStart.AddMinutes(3 + i), Opus, 0, 10_000, 0, 0, 0, false),
                        WakeLedger.Typed, Maybe<DateTimeOffset>.None)),
                new DigestCall("old", Call("old-0", WindowStart.AddMinutes(-20), written1h: 1_000_000), "limit-resume",
                    Maybe.From(WindowStart.AddMinutes(-20))),
            ],
            Maybe<double>.None);

    [Fact]
    public void The_burst_is_split_by_the_road_that_woke_each_call()
    {
        var rows = UsageDigest.ByCause(Morning(Maybe.From(1.85m)));

        Assert.Equal(["limit-resume", "stall-ask", "typed"], rows.Select(r => r.Cause));
        var resumes = rows[0];
        Assert.Equal(4, resumes.Sessions);
        Assert.Equal(12, resumes.Calls);
        Assert.Equal(13.44m, resumes.Dollars);
        // 13.44 of 15.69: the call from before the burst is not in it.
        Assert.Equal(13.44 / 15.69, resumes.Share, 3);
        Assert.Equal(2.00m, rows[1].Dollars);
        Assert.Equal(0.25m, rows[2].Dollars);
    }

    [Fact]
    public void The_top_sessions_carry_their_label_their_reload_and_their_transcript()
    {
        var top = UsageDigest.Top(Morning(Maybe.From(1.85m)));

        Assert.Equal(6, top.Count);
        var first = top[0];
        Assert.Equal("ls1", first.SessionId);
        Assert.Equal("a7604100 \"Find what used 64%\"", first.Label);
        Assert.Equal("limit-resume", first.Cause);
        Assert.Equal(3, first.Calls);
        Assert.Equal(400_000, first.FirstWritten);
        Assert.Equal(3.20m, first.FirstDollars);
        Assert.Equal(3.36m, first.Dollars);
        Assert.EndsWith("ls1.jsonl", first.Transcript);
        // A session the App could not label shows its short id.
        Assert.Equal("ls2", top[1].Label);
        Assert.Equal("manager", top.Single(r => r.SessionId == "u1").Label);
    }

    // The limit resumes did almost nothing for a point and more each; the stall ask worked on; typing is never Deskbar's waste.
    [Fact]
    public void Empty_wakes_are_deskbars_own_short_and_costly()
    {
        var empty = UsageDigest.EmptyWakes(Morning(Maybe.From(1.85m)));

        Assert.Equal(["ls1", "ls2", "ls3", "ls4"], empty.Select(w => w.SessionId).Order());
        Assert.All(empty, w => Assert.Equal(3, w.Calls));
        Assert.All(empty, w => Assert.Equal("limit-resume", w.Cause));
        Assert.All(empty, w => Assert.Equal(3.36m, w.Dollars));
    }

    // Deskbar task ee8fa37d: compactions are spend with a line of their own, no reload and no step of a wake. One wrote 1M cold
    // before a stall ask's reload, and one is all its session did in the burst.
    [Fact]
    public void A_compactions_own_call_is_spend_but_no_reload()
    {
        static DigestCall Compaction(string session) =>
            new(session, Call("c-" + session, WindowStart.AddMinutes(5), written1h: 1_000_000) with { Compaction = true }, "stall-ask",
                Maybe.From(WindowStart.AddMinutes(4)));
        var before = Morning(Maybe.From(1.85m));
        var after = before with { Calls = [.. before.Calls, Compaction("st1"), Compaction("alone")] };

        Assert.Equal(UsageDigest.EmptyWakes(before), UsageDigest.EmptyWakes(after));
        var top = UsageDigest.Top(after);
        Assert.Equal((200_000L, 10.00m), (top.Single(r => r.SessionId == "st1").FirstWritten, top.Single(r => r.SessionId == "st1").Dollars));
        Assert.Equal((0L, 8.00m), (top.Single(r => r.SessionId == "alone").FirstWritten, top.Single(r => r.SessionId == "alone").Dollars));
        var text = UsageDigest.Markdown(after, TimeZoneInfo.Utc);
        Assert.Contains("Compactions' own calls: 2, $16.00", text);
        Assert.Contains("written in one call): 5,", text);
    }

    // A wake whose last call is under two minutes old may still be working: it is not called empty yet.
    [Fact]
    public void A_wake_still_working_at_the_trip_is_not_empty()
    {
        var input = Morning(Maybe.From(1.85m)) with { At = WindowStart.AddSeconds(65).AddMinutes(3) };

        Assert.Empty(UsageDigest.EmptyWakes(input));
    }

    // A cheap short wake is no waste worth listing: under a point it is left out.
    [Fact]
    public void A_wake_under_a_point_is_not_listed()
    {
        var input = Morning(Maybe.From(10m));

        Assert.Empty(UsageDigest.EmptyWakes(input));
    }

    // k unknown: the window's spend on this machine over the reading, $15.69 over 10 points. The $8 call from before the
    // window began is not in it.
    [Fact]
    public void Without_k_it_is_estimated_from_the_reading()
    {
        var k = UsageDigest.DollarsPerPoint(Morning(Maybe<decimal>.None)).Value;

        Assert.True(k.Estimated);
        Assert.Equal(1.569m, k.Dollars);
    }

    [Fact]
    public void Without_k_and_with_a_low_or_stale_reading_there_is_none()
    {
        var low = Morning(Maybe<decimal>.None, new UsageWindow(0.02, WindowStart.AddHours(5), "allowed", Trip));
        var stale = Morning(Maybe<decimal>.None, new UsageWindow(0.90, WindowStart.AddMinutes(10), "allowed", Trip));

        Assert.True(UsageDigest.DollarsPerPoint(low).HasNoValue);
        Assert.True(UsageDigest.DollarsPerPoint(stale).HasNoValue);
    }

    [Fact]
    public void The_markdown_holds_every_table_in_local_time()
    {
        var text = UsageDigest.Markdown(Morning(Maybe.From(1.85m)), TimeZoneInfo.Utc);

        Assert.Contains("Window: 05:58 to 10:58, 10% used as read at 06:16", text);
        Assert.Contains("k: $1.85 per point.", text);
        Assert.Contains("- 06:16 fast-burn: 18 points in 15 minutes", text);
        Assert.Contains("Burst 05:58 to 06:16: 28 calls by 6 sessions", text);
        Assert.Contains("| limit-resume | 4 | 12 | $13.44 (7.3 pt) | 86% |", text);
        Assert.Contains("| a7604100 \"Find what used 64%\" | limit-resume | 3 | 400K ($3.20 (1.7 pt)) | $3.36 (1.8 pt) | `C:\\Users\\x\\.claude\\projects\\p\\ls1.jsonl` |", text);
        Assert.Contains("Cold reloads (100K or more written in one call): 5,", text);
        Assert.Contains("Empty wakes (Deskbar's own, 7 calls or fewer, a point or more): 4, $13.44 (7.3 pt).", text);
        Assert.Contains("- 06:00 limit-resume woke ls2: 3 calls", text);
        Assert.Contains("Spent elsewhere: not measured.", text);
    }

    [Fact]
    public void The_markdown_without_a_reading_says_so()
    {
        var input = Morning(Maybe<decimal>.None) with { FiveHour = null, SpentElsewhere = Maybe.From(12.5) };

        var text = UsageDigest.Markdown(input, TimeZoneInfo.Utc);

        Assert.Contains("Window: no current reading of the five-hour window.", text);
        Assert.Contains("k: not known yet", text);
        Assert.Contains("| limit-resume | 4 | 12 | $13.44 | 86% |", text);
        Assert.Contains("Spent elsewhere: the reading rose 12.5 points", text);
    }

    // From a transcript: each turn's first promptId line is its start, the ledger names what woke it, a call in a turn
    // nothing woke is typed, and a subagent's lines are not the session's turns.
    [Fact]
    public void Calls_from_a_transcript_take_the_cause_of_their_turn()
    {
        var at = WindowStart;
        var lines = new[]
        {
            User("p1", at.AddMinutes(1)),
            Assistant("m1", at.AddMinutes(1).AddSeconds(5), 300_000),
            User("p1", at.AddMinutes(1).AddSeconds(10)),
            Assistant("m2", at.AddMinutes(1).AddSeconds(15), 0),
            User("side", at.AddMinutes(2), sidechain: true),
            User("p2", at.AddMinutes(5)),
            Assistant("m3", at.AddMinutes(5).AddSeconds(5), 1_000),
        };
        var entries = new[] { new WakeEntry(at.AddMinutes(1).AddSeconds(-1), "s1", Maybe.From(Task), WakeReason.LimitResume) };

        var calls = UsageDigest.CallsOf("s1", lines, entries, at);

        Assert.Equal(["limit-resume", "limit-resume", "typed"], calls.Select(c => c.Cause));
        Assert.Equal(at.AddMinutes(1).AddSeconds(-1), calls[0].WokenAt.Value);
        Assert.True(calls[2].WokenAt.HasNoValue);
        Assert.Equal([at.AddMinutes(1), at.AddMinutes(5)], ClaudeTurns.StartsOf(lines));
        Assert.Single(UsageDigest.CallsOf("s1", lines, entries, at.AddMinutes(3)));
    }

    // Report #159: Deskbar's Stop hook blocked the woken turn's end, and the session's outcome came in that follow-up turn.
    // The follow-up has no wake of its own, so it is charged to the wake before it, marked FollowUp; a turn typed after it
    // is still typed. A meta line that only mentions a Stop hook inside its text is no follow-up.
    [Fact]
    public void A_turn_end_hook_follow_up_is_charged_to_the_wake_before_it()
    {
        var at = WindowStart;
        var lines = new[]
        {
            User("p1", at.AddMinutes(1)),
            Assistant("m1", at.AddMinutes(1).AddSeconds(5), 128_000),
            Meta("p2", at.AddMinutes(2), "Stop hook feedback:\nDeskbar, as your turn ended: run task ask with what they must do."),
            Assistant("m2", at.AddMinutes(2).AddSeconds(5), 2_000),
            Meta("p3", at.AddMinutes(3), "A skill's text that mentions the Stop hook feedback: in passing."),
            Assistant("m3", at.AddMinutes(3).AddSeconds(5), 1_000),
        };
        var entries = new[] { new WakeEntry(at.AddMinutes(1).AddSeconds(-1), "s1", Maybe.From(Task), WakeReason.WatchNudge) };

        var calls = UsageDigest.CallsOf("s1", lines, entries, at);

        Assert.Equal([at.AddMinutes(2)], ClaudeTurns.FollowUpsOf(lines));
        Assert.Equal(["watch-nudge", "watch-nudge", "typed"], calls.Select(c => c.Cause));
        Assert.Equal([false, true, false], calls.Select(c => c.FollowUp));
        Assert.Equal(calls[0].WokenAt, calls[1].WokenAt);
    }

    // Report #159: a wake whose outcome landed in its turn-end follow-up (a command and its reply there) did not find
    // nothing to do; one whose follow-up only stopped, in a single call, still did.
    [Fact]
    public void A_wake_with_a_working_turn_end_follow_up_is_not_empty()
    {
        var morning = Morning(Maybe.From(1.85m));
        DigestInput Following(params string[] keys) => morning with
        {
            Calls = morning.Calls.Select(c => keys.Contains(c.Call.Key) ? c with { FollowUp = true } : c).ToList(),
        };

        Assert.Equal(["ls2", "ls3", "ls4"], UsageDigest.EmptyWakes(Following("ls1-1", "ls1-2")).Select(w => w.SessionId).Order());
        Assert.Equal(["ls1", "ls2", "ls3", "ls4"], UsageDigest.EmptyWakes(Following("ls1-2")).Select(w => w.SessionId).Order());
    }

    // Report #159: with the audit's rate the digest counts points as cache writes at it, as the audit does. 400K at 2.0
    // per million is 0.8 of a point, under the empty-wake line, whatever k would have said.
    [Fact]
    public void Given_the_audits_rate_the_digest_counts_points_at_it()
    {
        var input = Morning(Maybe.From(1.85m)) with { PointsPerMillion = Maybe.From(2.0) };

        Assert.Empty(UsageDigest.EmptyWakes(input));
        Assert.Equal(0.8 * 3, UsageDigest.PointsOf(input, input.Calls.Where(c => c.SessionId is "ls1" or "ls2" or "ls3")).Value, 6);
        Assert.Contains("Points: cache writes at 2.0 per million tokens", UsageDigest.Markdown(input, TimeZoneInfo.Utc));
    }

    // Report #188: 402K written at the 1-hour price is $3.22, 6.3 points at the alarm's $0.51 a point and 3.9 at the
    // audit's 9.7 per million. The digest says both are the same calls, and why.
    [Fact]
    public void A_trip_priced_differently_is_priced_again_at_the_digests_rate()
    {
        var spent = UsageSpend.Of([Call("r", Trip, written1h: 402_000)]);
        string Text(ReckoningRate rate, Maybe<double> perMillion) => UsageDigest.Markdown(Morning(Maybe<decimal>.None) with
        {
            Trips = [new UsageTrip(Trip, "runaway", "one session spent 6.3 points in 15 minutes (cold)", new AlarmSpend(spent, rate))],
            PointsPerMillion = perMillion,
        }, TimeZoneInfo.Utc);

        Assert.Contains("The same calls are 3.9 points at this digest's rate. The alarm's 6.3 counts dollars without cache reads, "
            + "at $0.51 a point (learned in the window before).", Text(new(0.51m, UsageReckoning.FromBefore), Maybe.From(9.7)));
        // $3.216 at $0.825 a point is 3.9 as well: nothing to explain.
        Assert.DoesNotContain("The same calls", Text(new(0.825m, "learned"), Maybe.From(9.7)));
    }

    static string User(string prompt, DateTimeOffset at, bool sidechain = false) =>
        JsonSerializer.Serialize(new
        {
            promptId = prompt, type = "user", isSidechain = sidechain, message = new { role = "user", content = "go" },
            timestamp = at.UtcDateTime.ToString("O"),
        });

    // A line Claude Code writes as isMeta, such as a Stop hook's feedback (measured 2026-12-20 on 2.1.351 transcripts).
    static string Meta(string prompt, DateTimeOffset at, string text) =>
        JsonSerializer.Serialize(new
        {
            promptId = prompt, type = "user", isSidechain = false, isMeta = true, message = new { role = "user", content = text },
            timestamp = at.UtcDateTime.ToString("O"),
        });

    static string Assistant(string id, DateTimeOffset at, long written1h) =>
        JsonSerializer.Serialize(new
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
}
