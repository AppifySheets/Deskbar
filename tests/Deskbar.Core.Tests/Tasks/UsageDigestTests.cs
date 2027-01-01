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
    static DigestInput Morning(decimal k = 1.85m, UsageWindow? window = null) =>
        new(Trip, WindowStart,
            window ?? new UsageWindow(0.10, WindowStart.AddHours(5), "allowed", Trip),
            new ReckoningRate(k, "learned"),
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
        var rows = UsageDigest.ByCause(Morning());

        Assert.Equal(["limit-resume", "stall-ask", "typed"], rows.Select(r => r.Cause));
        var resumes = rows[0];
        Assert.Equal(4, resumes.Sessions);
        Assert.Equal(12, resumes.Calls);
        Assert.Equal(13.44m, resumes.Dollars);
        // $12.80 of $14.65, cache reads left out as in the points: the call from before the burst is not in it.
        Assert.Equal(12.80 / 14.65, resumes.Share, 3);
        Assert.Equal(2.00m, rows[1].Dollars);
        Assert.Equal(0.25m, rows[2].Dollars);
    }

    [Fact]
    public void The_top_sessions_carry_their_label_their_reload_and_their_transcript()
    {
        var top = UsageDigest.Top(Morning());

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
        var empty = UsageDigest.EmptyWakes(Morning());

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
        var before = Morning();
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
        var input = Morning() with { At = WindowStart.AddSeconds(65).AddMinutes(3) };

        Assert.Empty(UsageDigest.EmptyWakes(input));
    }

    // A cheap short wake is no waste worth listing: under a point it is left out.
    [Fact]
    public void A_wake_under_a_point_is_not_listed()
    {
        var input = Morning(10m);

        Assert.Empty(UsageDigest.EmptyWakes(input));
    }

    [Fact]
    public void The_markdown_holds_every_table_in_local_time()
    {
        var text = UsageDigest.Markdown(Morning(), TimeZoneInfo.Utc);

        Assert.Contains("Window: 05:58 to 10:58, 10% used as read at 06:16", text);
        Assert.Contains("Points: dollars without cache reads, at $1.85 a point (learned).", text);
        Assert.Contains("The tables below cover 05:58 to 06:16", text);
        Assert.Contains("- 06:16 fast-burn: 18 points in 15 minutes", text);
        Assert.Contains("Burst 05:58 to 06:16: 28 calls by 6 sessions", text);
        Assert.Contains("| limit-resume | 4 | 12 | $13.44 (6.9 pt) | 87% |", text);
        Assert.Contains("| Task | Woken by | Calls | First call wrote | Spent | Transcript |", text);
        Assert.Contains("| a7604100 \"Find what used 64%\" | limit-resume | 3 | 400K ($3.20 (1.7 pt)) | $3.36 (1.7 pt) | `C:\\Users\\x\\.claude\\projects\\p\\ls1.jsonl` |", text);
        Assert.Contains("Cold reloads (100K or more written in one call): 5,", text);
        Assert.Contains("Empty wakes (Deskbar's own, 7 calls or fewer, a point or more): 4, $13.44 (6.9 pt).", text);
        Assert.Contains("- 06:00 limit-resume woke ls2: 3 calls", text);
        Assert.Contains("Spent elsewhere: not measured.", text);
    }

    [Fact]
    public void The_markdown_without_a_reading_says_so()
    {
        var input = Morning() with { FiveHour = null, SpentElsewhere = Maybe.From(12.5) };

        var text = UsageDigest.Markdown(input, TimeZoneInfo.Utc);

        Assert.Contains("Window: no current reading of the five-hour window.", text);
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

    // Report #213, the shape of its session on 2026-12-29: the user's answer started helpers, and a watch nudge began the
    // session's next turn while they ran. The helpers' calls, the turn a helper's hand-back opens, and a helper started in
    // that turn all follow from the answer. A tool result's line carries the promptId of whatever turn the session is in by
    // then, so it must not move the helper to the nudge.
    [Fact]
    public void Helpers_and_their_hand_backs_are_charged_to_the_wake_that_started_them()
    {
        var at = WindowStart;
        var lines = new[]
        {
            User("answer", at),
            Assistant("m1", at.AddSeconds(5), 1_000),
            User("nudge", at.AddMinutes(10)),
            Assistant("m2", at.AddMinutes(10).AddSeconds(5), 1_000),
            HandBack("back", at.AddMinutes(20), "h1"),
            Assistant("m3", at.AddMinutes(20).AddSeconds(5), 1_000),
            User("typed", at.AddMinutes(30)),
            Assistant("m4", at.AddMinutes(30).AddSeconds(5), 1_000),
            HelperUser("h1", "answer", at.AddMinutes(1)),
            Assistant("h1-1", at.AddMinutes(2), 1_000, helper: "h1"),
            HelperUser("h1", "nudge", at.AddMinutes(11), toolResult: true),
            Assistant("h1-2", at.AddMinutes(12), 1_000, helper: "h1"),
            HelperUser("h2", "back", at.AddMinutes(21)),
            Assistant("h2-1", at.AddMinutes(31), 1_000, helper: "h2"),
        };
        var entries = new[]
        {
            new WakeEntry(at.AddSeconds(-1), "s1", Maybe.From(Task), WakeReason.UserComment),
            new WakeEntry(at.AddMinutes(10).AddSeconds(-1), "s1", Maybe.From(Task), WakeReason.WatchNudge),
        };

        var causes = UsageDigest.CallsOf("s1", lines, entries, at).ToDictionary(c => c.Call.Key.Split('|')[0], c => (c.Cause, c.WokenAt));

        Assert.All(["m1", "h1-1", "h1-2", "m3", "h2-1"],
            key => Assert.Equal(("user-comment", Maybe.From(at.AddSeconds(-1))), causes[key]));
        Assert.Equal("watch-nudge", causes["m2"].Cause);
        Assert.Equal("typed", causes["m4"].Cause);
    }

    // Report #213 again: a compaction's summary prepared ahead is written into the later turn that uses it, with the time it
    // was prepared. The turn begins at its own first line, not then.
    [Fact]
    public void A_summary_prepared_ahead_does_not_date_the_turn_that_uses_it()
    {
        var at = WindowStart;

        Assert.Equal([at.AddMinutes(10), at.AddMinutes(50)],
            ClaudeTurns.StartsOf([User("p1", at.AddMinutes(10)), User("p2", at.AddMinutes(50)), Summary("p2", at)]));
    }

    // A helper its session writes to again (a line whose origin is "coordinator") works for the turn that wrote to it from
    // there on. What it did before stays with the turn that started it.
    [Fact]
    public void A_helper_written_to_again_is_charged_to_the_turn_that_wrote()
    {
        var at = WindowStart;
        var lines = new[]
        {
            User("answer", at),
            User("nudge", at.AddMinutes(10)),
            HelperUser("h1", "answer", at.AddMinutes(1)),
            Assistant("h1-1", at.AddMinutes(2), 1_000, helper: "h1"),
            HelperUser("h1", "nudge", at.AddMinutes(11), coordinator: true),
            Assistant("h1-2", at.AddMinutes(12), 1_000, helper: "h1"),
        };
        var entries = new[]
        {
            new WakeEntry(at.AddSeconds(-1), "s1", Maybe.From(Task), WakeReason.UserComment),
            new WakeEntry(at.AddMinutes(10).AddSeconds(-1), "s1", Maybe.From(Task), WakeReason.WatchNudge),
        };

        Assert.Equal(["user-comment", "watch-nudge"], UsageDigest.CallsOf("s1", lines, entries, at).Select(c => c.Cause));
    }

    // A wake recorded while its session was busy, with a helper's hand-back beginning a turn before the wake's own: the
    // hand-back must not use the wake up, or the turn it did start would read as "typed".
    [Fact]
    public void A_hand_back_leaves_a_waiting_wake_for_the_turn_after_it()
    {
        var at = WindowStart;
        var lines = new[]
        {
            User("answer", at),
            HelperUser("h1", "answer", at.AddMinutes(1)),
            HandBack("back", at.AddMinutes(20), "h1"),
            Assistant("m1", at.AddMinutes(20).AddSeconds(5), 1_000),
            User("nudge", at.AddMinutes(21)),
            Assistant("m2", at.AddMinutes(21).AddSeconds(5), 1_000),
        };
        var entries = new[]
        {
            new WakeEntry(at.AddSeconds(-1), "s1", Maybe.From(Task), WakeReason.UserComment),
            new WakeEntry(at.AddMinutes(19), "s1", Maybe.From(Task), WakeReason.WatchNudge, IntoTurn: true),
        };

        Assert.Equal(["user-comment", "watch-nudge"], UsageDigest.CallsOf("s1", lines, entries, at).Select(c => c.Cause));
    }

    // Report #159: a wake whose outcome landed in its turn-end follow-up (a command and its reply there) did not find
    // nothing to do; one whose follow-up only stopped, in a single call, still did.
    [Fact]
    public void A_wake_with_a_working_turn_end_follow_up_is_not_empty()
    {
        var morning = Morning();
        DigestInput Following(params string[] keys) => morning with
        {
            Calls = morning.Calls.Select(c => keys.Contains(c.Call.Key) ? c with { FollowUp = true } : c).ToList(),
        };

        Assert.Equal(["ls2", "ls3", "ls4"], UsageDigest.EmptyWakes(Following("ls1-1", "ls1-2")).Select(w => w.SessionId).Order());
        Assert.Equal(["ls1", "ls2", "ls3", "ls4"], UsageDigest.EmptyWakes(Following("ls1-2")).Select(w => w.SessionId).Order());
    }

    // Report #201: just after a reset the burst reaches into the window before, which the audit's range does not.
    [Fact]
    public void A_burst_that_began_before_the_reset_says_what_the_audit_leaves_out()
    {
        var text = UsageDigest.Markdown(Morning() with { BurstFrom = WindowStart.AddMinutes(-25) }, TimeZoneInfo.Utc);

        Assert.Contains("The audit starts at the reset, 05:58, so it leaves out what came before it.", text);
        Assert.DoesNotContain("The audit starts", UsageDigest.Markdown(Morning(), TimeZoneInfo.Utc));
    }

    // A fork repeats its parent's calls: the parent, given first, keeps them.
    [Fact]
    public void A_call_a_fork_copied_counts_once_for_its_parent()
    {
        var parent = Wake("parent", "typed", Trip, 200_000, 1).ToList();
        var fork = parent.Select(c => c with { SessionId = "fork" }).Append(new DigestCall("fork", Call("own", Trip), "typed", Maybe<DateTimeOffset>.None));

        Assert.Equal(["parent", "parent", "fork"], UsageDigest.Once(parent.Concat(fork)).Select(c => c.SessionId));
    }

    // Reports #159, #188 and #201: one spend, one figure. A session writes 402K in a window whose learned $0.51 a point
    // counts another computer's points too. The alarm, its task's title, the digest and the audit all say 2.7 points, and
    // the alarm does not trip on the 6.3 that rate would make.
    [Fact]
    public void The_alarm_its_title_the_digest_and_the_audit_give_one_figure()
    {
        var at = Trip.AddMinutes(-5);
        var calls = new[] { new DigestCall("s1", Call("r", at, written1h: 402_000), "queued-start", Maybe.From(at)) };
        var checks = UsageAlarm.Check(new AlarmInput(Trip, new(0.51m, "learned over 180 min and 85 points"),
            new UsageLedger(calls.Select(c => c.Call)), calls, []), null);
        var runaway = checks.Single(c => c.Signal == UsageSignal.Runaway);
        var trip = UsageAlarm.TripOf(runaway, Trip);

        Assert.False(runaway.Tripped);
        Assert.Contains("one session spent 2.7 points", UsageInvestigations.Title(trip, TimeZoneInfo.Utc));
        var digest = UsageDigest.Markdown(Morning() with { Rate = trip.Rate!, Trips = [trip], Calls = calls }, TimeZoneInfo.Utc);
        Assert.Contains("| queued-start | 1 | 1 | $3.22 (2.7 pt) | 100% |", digest);
        // The meter's 16 points would not change the audit's rate: the trip's is given.
        var audit = UsageAudit.Build(new AuditInput(WindowStart, Trip, true, [], calls,
            [new UsageEvent(Trip, UsageEventKind.Reading, Maybe<Guid>.None, "Read 16% of the five-hour window (resets 10:58)")],
            Maybe<DateTimeOffset>.None, Rate: trip.Rate));
        Assert.Equal(runaway.Value, audit.Explained, 9);
        Assert.Equal(trip.Rate, audit.Rate);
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

    // A compaction's summary, as Claude Code writes it into the turn that uses it (measured 2026-12-30 on 2.1.358).
    static string Summary(string prompt, DateTimeOffset at) =>
        JsonSerializer.Serialize(new
        {
            promptId = prompt, type = "user", isSidechain = false, isCompactSummary = true,
            message = new { role = "user", content = "This session is being continued" }, timestamp = at.UtcDateTime.ToString("O"),
        });

    // The turn a helper's hand-back opens: a prompt of the session's own whose origin names the helper (measured 2026-12-29).
    static string HandBack(string prompt, DateTimeOffset at, string helper) =>
        JsonSerializer.Serialize(new
        {
            promptId = prompt, type = "user", isMeta = true, origin = new { kind = "peer", from = helper },
            message = new { role = "user", content = "[Subagent hand-back] done" }, timestamp = at.UtcDateTime.ToString("O"),
        });

    // A user line of a helper's own transcript: its instructions, a message its session sent it later, or a tool's result.
    static string HelperUser(string helper, string prompt, DateTimeOffset at, bool toolResult = false, bool coordinator = false) =>
        JsonSerializer.Serialize(new
        {
            promptId = prompt, type = "user", isSidechain = true, agentId = helper,
            origin = coordinator ? new { kind = "coordinator" } : null,
            message = new { role = "user", content = toolResult ? (object)new[] { new { type = "tool_result", content = "ok" } } : "go" },
            timestamp = at.UtcDateTime.ToString("O"),
        });

    static string Assistant(string id, DateTimeOffset at, long written1h, string? helper = null) =>
        JsonSerializer.Serialize(new
        {
            isSidechain = helper is not null, agentId = helper,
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
