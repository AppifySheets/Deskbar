using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The usage audit (UsageAudit; docs/superpowers/specs/2026-12-07-usage-audit-design.md), on a fixture shaped like the evening
// of 2026-12-01 that task 7b445bda audited by hand: a window from 16:00 to 21:00 (UTC here, so times read as written), the
// meter at 76% by 19:07 and 95% by 19:54, Deskbar's own wakes reloading cold sessions one after another, a keep-warm ping
// and a compaction the ledger cannot name, the user's own comment, and a call from before the wake ledger began.
public sealed class UsageAuditTests
{
    static readonly DateTimeOffset From = new(2026, 12, 1, 16, 0, 0, TimeSpan.Zero);
    static readonly DateTimeOffset To = From.AddHours(5);
    static readonly DateTimeOffset LedgerFrom = From.AddMinutes(30);
    const string Opus = "claude-opus-5-5";

    static readonly Guid TaskA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    static readonly Guid TaskB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    static readonly Guid TaskC = Guid.Parse("cccccccc-0000-0000-0000-000000000003");
    static readonly Guid TaskD = Guid.Parse("dddddddd-0000-0000-0000-000000000004");

    static DateTimeOffset At(int hour, int minute) => new(2026, 12, 1, hour, minute, 0, TimeSpan.Zero);

    static DigestCall Call(string session, DateTimeOffset at, long written, string cause, DateTimeOffset? woken = null) =>
        new(session, new UsageCall($"{session}-{at:HHmmss}-{written}", at, Opus, 0, 0, written, 0, 0, false), cause,
            woken is { } w ? Maybe.From(w) : Maybe<DateTimeOffset>.None);

    // The same as a compaction's own call, which also read 1K of the cache and sent 2K of plain input.
    static DigestCall Compacting(string session, DateTimeOffset at, long written, string cause, DateTimeOffset? woken = null) =>
        Call(session, at, written, cause, woken) is var made
            ? made with { Call = made.Call with { Compaction = true, Read = 1_000, Input = 2_000 } }
            : made;

    static UsageEvent Event(DateTimeOffset at, UsageEventKind kind, Guid? task, string text) =>
        new(at, kind, task is { } id ? Maybe.From(id) : Maybe<Guid>.None, text);

    static AuditInput Evening(bool wholeWindow = true, IReadOnlyList<UsageEvent>? events = null) =>
        new(From, To, wholeWindow,
            [
                new AuditSession("a1", "aaaaaaaa \"Reserve resumed\"", Maybe.From(TaskA), "a1.jsonl"),
                new AuditSession("b1", "bbbbbbbb \"Kept warm\"", Maybe.From(TaskB), "b1.jsonl"),
                new AuditSession("c1", "cccccccc \"Compacted\"", Maybe.From(TaskC), "c1.jsonl"),
                new AuditSession("d1", "dddddddd \"Your work\"", Maybe.From(TaskD), "d1.jsonl"),
                new AuditSession("m1", "manager", Maybe<Guid>.None, "m1.jsonl"),
            ],
            [
                // Before the ledger: 100K typed, which is "unknown".
                Call("d1", At(16, 10), 100_000, WakeLedger.Typed),
                // A reserve resume at 19:10 that reloads 300K cold and stops after two more calls: not compacted, and
                // nothing to do. 300K is 2.03 points.
                Call("a1", At(19, 10), 300_000, "reserve-resume", At(19, 10)),
                Call("a1", At(19, 11), 0, "reserve-resume", At(19, 10)),
                Call("a1", At(19, 12), 0, "reserve-resume", At(19, 10)),
                // A keep-warm ping's turn at 18:00 (typed in the ledger's eyes), then a cold 200K reload at 18:40 on a
                // stall ask: keep-warm missed it.
                Call("b1", At(18, 0), 10_000, WakeLedger.Typed),
                Call("b1", At(18, 40), 200_000, "stall-ask", At(18, 40)),
                Call("b1", At(18, 41), 50_000, "stall-ask", At(18, 40)),
                .. Enumerable.Range(2, 10).Select(i => Call("b1", At(18, 40 + i), 0, "stall-ask", At(18, 40))),
                // A compaction's 180K at 19:30, recorded under the wake that asked for it, as ClaudeSessions.RunCompaction
                // does (so not "typed"), then the resume writes 20K and works on.
                Compacting("c1", At(19, 30), 180_000, "machine-busy-resume", At(19, 30)),
                Call("c1", At(19, 33), 20_000, "machine-busy-resume", At(19, 33)),
                .. Enumerable.Range(1, 10).Select(i => Call("c1", At(19, 33 + i), 5_000, "machine-busy-resume", At(19, 33))),
                // The user's comment at 19:50: 500K over two calls.
                Call("d1", At(19, 50), 400_000, "user-comment", At(19, 50)),
                Call("d1", At(19, 51), 100_000, "user-comment", At(19, 50)),
                // The manager, woken at 17:00.
                Call("m1", At(17, 0), 100_000, "manager-wake", At(17, 0)),
                // Outside the range: not counted.
                Call("a1", To.AddMinutes(5), 1_000_000, "reserve-resume", To.AddMinutes(5)),
            ],
            events ??
            [
                Event(At(16, 5), UsageEventKind.Reading, null, "Read 2% of the five-hour window (resets 21:00), week 40%"),
                Event(At(19, 7), UsageEventKind.Reading, null, "Read 76% of the five-hour window (resets 21:00), week 60%"),
                Event(At(19, 20), UsageEventKind.Reading, null, "Read 86% of the five-hour window (resets 21:00), week 61%"),
                Event(At(19, 54), UsageEventKind.Reading, null, "Read 95% of the five-hour window (resets 21:00), week 62%"),
                Event(At(18, 0), UsageEventKind.KeepWarm, TaskB, "Keep-warm ping to Kept warm, its cache would go cold otherwise: about 0.1 points until its reply is read"),
                Event(At(18, 0).AddSeconds(5), UsageEventKind.KeepWarm, TaskB, "Keep-warm ping to Kept warm cost 0.1 points: read 190000, wrote 10000 of 200000 tokens"),
                Event(At(19, 32), UsageEventKind.Compact, TaskC, "Compacted: compacted before its resume, 180000 to 20000 tokens"),
            ],
            Maybe.From(LedgerFrom));

    // What the fixture's cache writes cost: $8 a million at Opus 5.5's 1-hour price (plain input is $4), over the default rate.
    static double Points(long written, long input = 0) =>
        UsageReckoning.PointsOf((written * 8m + input * 4m) / 1_000_000m, UsageReckoning.Default);

    [Fact]
    public void Points_are_dollars_without_cache_reads_at_the_rate()
    {
        var read = Call("a1", At(19, 0), 300_000, "typed") is var made ? made with { Call = made.Call with { Read = 5_000_000 } } : made;
        var report = UsageAudit.Build(Evening() with { Calls = [read] });

        Assert.Equal(2.40 / 1.18, report.Explained, 6);
    }

    [Fact]
    public void The_ledgers_blind_spots_are_named_from_the_usage_log()
    {
        var calls = UsageAudit.Counted(Evening());

        Assert.Equal(UsageAudit.Unknown, calls.Single(c => c.Call.At == At(16, 10)).Cause);
        Assert.Equal(UsageAudit.KeepWarm, calls.Single(c => c.SessionId == "b1" && c.Call.At == At(18, 0)).Cause);
        Assert.Equal(UsageAudit.Compaction, calls.Single(c => c.SessionId == "c1" && c.Call.At == At(19, 30)).Cause);
        // A call the ledger named keeps its name, and nothing outside the range is counted.
        Assert.Equal("user-comment", calls.Single(c => c.SessionId == "d1" && c.Call.At == At(19, 50)).Cause);
        Assert.DoesNotContain(calls, c => c.Call.At > To);
    }

    [Fact]
    public void Without_a_ledger_every_typed_call_is_unknown()
    {
        var calls = UsageAudit.Counted(Evening() with { LedgerFrom = Maybe<DateTimeOffset>.None, Events = [] });

        // The 18:00 ping's call is typed in the ledger's eyes; with no ledger and no usage log to name it, it is unknown.
        Assert.Equal(UsageAudit.Unknown, calls.Single(c => c.SessionId == "b1" && c.Call.At == At(18, 0)).Cause);
    }

    [Fact]
    public void Deskbar_own_spend_is_set_against_yours()
    {
        var report = UsageAudit.Build(Evening());

        // Yours: the comment's 500K. Unknown: the pre-ledger 100K. Deskbar's: everything else.
        Assert.Equal(Points(500_000), report.PointsOf(AuditSide.Yours), 6);
        Assert.Equal(Points(100_000), report.PointsOf(AuditSide.Unknown), 6);
        Assert.Equal(report.Explained - report.PointsOf(AuditSide.Yours) - report.PointsOf(AuditSide.Unknown),
            report.PointsOf(AuditSide.Deskbar), 6);
        Assert.Equal(AuditSide.Deskbar, UsageAudit.SideOf(UsageAudit.KeepWarm));
        Assert.Equal(AuditSide.Yours, UsageAudit.SideOf("manager-relay"));
    }

    [Fact]
    public void The_meter_of_a_whole_window_rose_by_its_last_reading()
    {
        Assert.Equal(95, UsageAudit.MeterRose(Evening()).Value);
        // A range that is not a whole window rises from its first reading.
        Assert.Equal(93, UsageAudit.MeterRose(Evening(wholeWindow: false)).Value);
    }

    [Fact]
    public void A_reset_inside_a_range_starts_the_next_stretch_from_zero()
    {
        var input = Evening(wholeWindow: false, events:
        [
            Event(At(16, 0), UsageEventKind.Reading, null, "Read 60% of the five-hour window (resets 17:00)"),
            Event(At(16, 50), UsageEventKind.Reading, null, "Read 80% of the five-hour window (resets 17:00)"),
            Event(At(17, 10), UsageEventKind.Reading, null, "Read 5% of the five-hour window (resets 22:05)"),
            Event(At(18, 0), UsageEventKind.Reading, null, "Read 30% of the five-hour window (resets 22:05)"),
        ]);

        Assert.Equal(20 + 30, UsageAudit.MeterRose(input).Value);
    }

    [Fact]
    public void A_ranges_rise_starts_at_the_last_reading_before_it()
    {
        // Readings are logged only when the figure moves: the 50% at 15:30 is where the range's first stretch starts.
        var input = Evening(wholeWindow: false, events:
        [
            Event(From.AddMinutes(-30), UsageEventKind.Reading, null, "Read 50% of the five-hour window (resets 17:00)"),
            Event(From.AddMinutes(50), UsageEventKind.Reading, null, "Read 80% of the five-hour window (resets 17:00)"),
        ]);

        Assert.Equal(30, UsageAudit.MeterRose(input).Value);
    }

    [Fact]
    public void The_tasks_carry_their_reloads_and_compactions()
    {
        var report = UsageAudit.Build(Evening());

        var compacted = report.ByTask.Single(r => r.Label.StartsWith("cccccccc", StringComparison.Ordinal));
        Assert.Equal(1, compacted.Compactions);
        // The compaction's own 180K write is not a cold reload.
        Assert.Equal(0, compacted.Reloads);
        var resumed = report.ByTask.Single(r => r.Label.StartsWith("aaaaaaaa", StringComparison.Ordinal));
        Assert.Equal(1, resumed.Reloads);
        Assert.Equal("reserve-resume", resumed.Cause);
        Assert.Equal(report.ByTask.Max(r => r.Points), report.ByTask[0].Points);
    }

    [Fact]
    public void The_avoidable_list_names_each_kind_of_suspect()
    {
        var avoidable = UsageAudit.Build(Evening()).Avoidable;

        var missed = Assert.Single(avoidable, a => a.Kind == AuditSuspect.KeepWarmMissed);
        Assert.Equal(At(18, 40), missed.At);
        Assert.Equal(200_000, missed.Written);
        var notCompacted = Assert.Single(avoidable, a => a.Kind == AuditSuspect.NotCompacted);
        Assert.Equal("a1", notCompacted.SessionId);
        // a1's reserve resume also found nothing to do, but its reload is listed already: each call counts once.
        Assert.DoesNotContain(avoidable, a => a.Kind == AuditSuspect.NothingToDo);
        // The user's comment is never avoidable, however large its reload, and the busy resume after the compaction did work.
        Assert.DoesNotContain(avoidable, a => a.SessionId is "d1" or "c1");
    }

    [Fact]
    public void A_wake_that_found_nothing_to_do_is_listed_once_and_never_a_compaction()
    {
        var evening = Evening();
        var input = evening with
        {
            Calls =
            [
                .. evening.Calls,
                // A watch nudge at 17:30 that writes 170K over two calls and stops: nothing to do, and no other suspect.
                Call("b1", At(17, 30), 110_000, "watch-nudge", At(17, 30)),
                Call("b1", At(17, 31), 60_000, "watch-nudge", At(17, 30)),
            ],
        };

        var empty = Assert.Single(UsageAudit.Build(input).Avoidable, a => a.Kind == AuditSuspect.NothingToDo);

        Assert.Equal(("b1", 2, "watch-nudge"), (empty.SessionId, empty.Calls, empty.Cause));
    }

    [Fact]
    public void The_guards_get_a_line_each()
    {
        var report = UsageAudit.Build(Evening());

        // Keep-warm's cost is its ping's own call (10K written), not the log's rounded "cost 0.1 points".
        Assert.Equal(new AuditKeepWarm(1, 1, Points(10_000), 0), report.KeepWarm);
        Assert.Equal(1, report.Compaction.Count);
        // The resume's first call after it (20K at 19:33), and apart from it the compaction's own call
        // ($1.44 written and $0.008 of plain input).
        Assert.Equal(Points(20_000), report.Compaction.Points, 6);
        Assert.Equal(new AuditOwnCalls(1, Points(180_000, 2_000), 180_000, 1_000, 2_000), report.Compaction.Own);
        Assert.Equal(Points(160_000), report.Compaction.Saved, 6);
        // The meter first read 85% or more at 19:20; after it Deskbar's own spent the compaction and the busy resume
        // (180K + 20K + 50K) and you the comment (500K).
        Assert.Equal(At(19, 20), report.Pace.CrossedAt.Value);
        Assert.Equal(Points(250_000, 2_000), report.Pace.DeskbarPast, 6);
        Assert.Equal(Points(500_000), report.Pace.YoursPast, 6);
    }

    // Deskbar-reports #188: an automatic compaction is in the transcript only, so it is counted from there; the one Deskbar
    // ran is in the usage log and the transcript both, and counts once.
    [Fact]
    public void Compactions_missing_from_the_usage_log_are_counted_from_the_transcripts()
    {
        static string Line(string id, DateTimeOffset at, long before, bool sidechain = false) =>
            $$$"""{"isSidechain":{{{(sidechain ? "true" : "false")}}},"type":"system","subtype":"compact_boundary","compactMetadata":{"trigger":"auto","preTokens":{{{before}}}},"timestamp":"{{{at.UtcDateTime:O}}}","uuid":"{{{id}}}"}""";
        var auto = ClaudeUsage.CompactionsOf(
            [Line("x", At(19, 52), 400_000), Line("x", At(19, 52), 400_000), Line("sub", At(19, 52), 90_000, sidechain: true), "{\"type\":\"user\"}"]);
        Assert.Equal([new CompactBoundary("x", At(19, 52), 400_000, Automatic: true)], auto);

        var ran = new CompactBoundary("ran", At(19, 31), 180_000);
        var late = new CompactBoundary("late", To.AddMinutes(1), 1);
        var input = Evening() with { Boundaries = [("d1", auto[0]), ("c1", ran), ("a1", late)] };
        var report = UsageAudit.Build(input);

        int Of(string task) => report.ByTask.Single(r => r.Label.StartsWith(task, StringComparison.Ordinal)).Compactions;
        Assert.Equal((1, 1, 0), (Of("dddddddd"), Of("cccccccc"), Of("aaaaaaaa")));
        Assert.Equal((1, 1, 400_000L), (report.Compaction.Count, report.Compaction.Unlogged, report.Compaction.UnloggedBefore));
        Assert.Contains("The transcripts record 1 more, 1 of them automatic, from 400K of context.",
            UsageAudit.Markdown(report, "Usage audit", TimeZoneInfo.Utc));

        // Its session made no call in the range, so the audit does not know it: the size in the log's line still matches.
        Assert.Empty(UsageAudit.UnloggedCompactions(Evening() with { Boundaries = [("gone", ran)] }));
    }

    // Deskbar task ee8fa37d: a cold compaction Claude Code ran by itself writes as much as a reload and is none, nor does its
    // price make the wake it ran in one that found nothing to do. It is still that turn's spend, a keep-warm ping near it or not.
    [Fact]
    public void An_automatic_compactions_call_is_spend_but_no_suspect()
    {
        var evening = Evening();
        var before = UsageAudit.Build(evening);
        var after = UsageAudit.Build(evening with
        {
            Calls =
            [
                .. evening.Calls,
                Call("b1", At(18, 0).AddSeconds(30), 1_000, "watch-nudge", At(18, 0)),
                Compacting("b1", At(18, 1), 319_630, "watch-nudge", At(18, 0)),
            ],
        });

        Assert.Equal(before.Avoidable, after.Avoidable);
        Assert.Equal(before.ByTask.Sum(r => r.Reloads), after.ByTask.Sum(r => r.Reloads));
        Assert.Equal(Points(319_630, 2_000), after.ByCause.Single(r => r.Cause == "watch-nudge").Points, 6);
        Assert.Equal(2, after.Compaction.Own!.Count);
    }

    [Fact]
    public void The_markdown_says_what_a_person_needs()
    {
        var text = UsageAudit.Markdown(UsageAudit.Build(Evening()), "Usage audit 12-01 16:00 to 21:00", TimeZoneInfo.Utc);

        Assert.StartsWith("Usage audit 12-01 16:00 to 21:00 (last read 95%).", text);
        Assert.Contains("at $1.18 a point (the default)", text);
        Assert.Contains("the meter rose 95.0, so", text);
        Assert.Contains("| Deskbar's own |", text);
        Assert.Contains("| Unknown (before the wake ledger) |", text);
        Assert.Contains("| reserve-resume | Deskbar |", text);
        Assert.Contains("1 cold reload keep-warm should have caught", text);
        Assert.Contains("1 large reload not compacted first", text);
        // a1's reserve resume is listed as the reload it was, not a second time as a wake with nothing to do.
        Assert.DoesNotContain("19:10 reserve-resume woke aaaaaaaa", text);
        // The ping's own call, 10K written: 0.068 points, to two decimals.
        Assert.Contains("Keep-warm: 1 ping to 1 task, 0.07 points; 1 cold reload it should have caught (above).", text);
        Assert.Contains("Compaction: 1 before a resume", text);
        Assert.Contains("The compactions' own calls (subagents' included), 1 in this range and counted above, cost 1.2 points: 180K written, 1K read from the cache and 2K sent uncached", text);
        Assert.Contains("Pace: the meter read 85% or more from 19:20", text);
        Assert.DoesNotContain("—", text);
    }

    [Fact]
    public void An_empty_range_says_so()
    {
        var input = Evening() with { Calls = [], Events = [] };

        var text = UsageAudit.Markdown(UsageAudit.Build(input), "Usage audit 16:00 to 21:00", TimeZoneInfo.Utc);

        Assert.Contains("no reading in this range", text);
        Assert.EndsWith("No calls on this machine in this range.", text);
    }

    // REPORT #159. A watch-nudge wake writing 168K over three calls, beside 7M of the user's own work, in a whole window
    // the meter read at 16%. At the default rate the transcripts explain about 49 points, far above the meter, so the rate is
    // scaled to it and the wake is worth about 0.38 of a point: not empty, in the audit and in the digest given its rate.
    static AuditInput Nudged(IReadOnlyList<UsageEvent> events, int followUps = 0) =>
        new(From, To, true,
            [
                new AuditSession("w1", "aaaaaaaa \"Nudged\"", Maybe.From(TaskA), "w1.jsonl"),
                new AuditSession("d1", "dddddddd \"Your work\"", Maybe.From(TaskD), "d1.jsonl"),
            ],
            [
                Call("w1", At(17, 0), 128_000, "watch-nudge", At(17, 0)),
                Call("w1", At(17, 1), 40_000, "watch-nudge", At(17, 0)) with { FollowUp = followUps >= 2 },
                Call("w1", At(17, 2), 0, "watch-nudge", At(17, 0)) with { FollowUp = followUps >= 1 },
                .. Enumerable.Range(0, 7).Select(i => Call("d1", At(18, i), 1_000_000, "user-comment", At(18, 0))),
            ],
            events,
            Maybe.From(From));

    static readonly UsageEvent[] Sixteen = [Event(At(19, 0), UsageEventKind.Reading, null, "Read 16% of the five-hour window (resets 21:00)")];

    [Fact]
    public void A_fit_that_runs_high_is_scaled_to_the_meter_and_the_digest_agrees()
    {
        var input = Nudged(Sixteen);
        var report = UsageAudit.Build(input);

        Assert.Equal(7.168m * 8m / 16m, report.Rate.DollarsPerPoint, 6);
        Assert.Equal(16, report.Explained, 6);
        Assert.DoesNotContain(report.Avoidable, a => a.Kind == AuditSuspect.NothingToDo);
        var digest = new DigestInput(To, From, null, report.Rate, [], [], input.Calls, Maybe<double>.None);
        Assert.Empty(UsageDigest.EmptyWakes(digest));
        Assert.Contains("a point (scaled to the meter over this range). The default $1.18 would explain 48.6 here against a meter rise of 16.0.", UsageAudit.Markdown(report, "Usage audit", TimeZoneInfo.Utc));
    }

    // Calls after the range's last reading are not set against its rise: the meter has not seen them yet.
    [Fact]
    public void Calls_after_the_last_reading_do_not_scale_the_fit()
    {
        var input = Nudged(Sixteen);
        var later = input with { Calls = [.. input.Calls, Call("d1", At(20, 0), 5_000_000, "user-comment", At(20, 0))] };

        Assert.Equal(UsageAudit.Build(input).Rate, UsageAudit.Build(later).Rate);
    }

    // A meter above the sum is never scaled up to: the gap may be another computer's.
    [Fact]
    public void A_fit_that_runs_low_keeps_its_rate()
    {
        Assert.Equal(UsageReckoning.Default, UsageAudit.Build(Evening()).Rate);
        Assert.Equal(UsageReckoning.Default, UsageAudit.Build(Nudged([])).Rate);
    }

    // Unscaled (no reading), the same wake is 1.14 points and empty in both comments; with a turn-end follow-up that
    // worked (two calls), in neither; one that only stopped (one call) changes nothing.
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void The_audit_and_the_digest_call_the_same_wakes_empty(int followUps, bool empty)
    {
        var input = Nudged([], followUps);
        var report = UsageAudit.Build(input);
        var digest = new DigestInput(To, From, null, report.Rate, [], [], input.Calls, Maybe<double>.None);

        Assert.Equal(empty, report.Avoidable.Any(a => a.Kind == AuditSuspect.NothingToDo && a.SessionId == "w1"));
        Assert.Equal(empty, UsageDigest.EmptyWakes(digest).Any(w => w.SessionId == "w1"));
    }

    // Report #211: the wake ledger has no entry for a keep-warm ping, so the digest listed one-call pings as "typed" beside an
    // audit that named them from the usage log. Both of the digest's tables now say what the audit says.
    [Fact]
    public void The_digest_names_a_keep_warm_ping_as_the_audit_does()
    {
        var input = Evening();
        var ping = Assert.Single(input.Calls, c => c.SessionId == "b1" && c.Call.At == At(18, 0));
        Assert.Equal(WakeLedger.Typed, ping.Cause);

        var named = UsageAudit.WithKeepWarm(input.Calls, input.Sessions, input.Events);
        var digest = new DigestInput(At(18, 5), At(17, 55), null, UsageReckoning.Default, [], [], named, Maybe<double>.None);

        Assert.Equal([UsageAudit.KeepWarm], UsageDigest.ByCause(digest).Select(r => r.Cause));
        Assert.Equal(UsageAudit.KeepWarm, Assert.Single(UsageDigest.Top(digest)).Cause);
        // Only the ping changed: every other call keeps the ledger's name.
        Assert.Equal(input.Calls.Where(c => c != ping), named.Where(c => c.Cause != UsageAudit.KeepWarm));
    }

    // A ping whose turn folded into the wake before it is no step of that wake, in the digest as in the audit: the wake
    // stays empty with it, and the ping's own call is not counted among the wake's.
    [Fact]
    public void A_ping_folded_into_a_wake_is_not_one_of_its_calls()
    {
        var input = Evening() with
        {
            Calls =
            [
                Call("b1", At(17, 30), 170_000, "watch-nudge", At(17, 30)),
                Call("b1", At(18, 0), 10_000, "watch-nudge", At(17, 30)),
            ],
        };
        var named = UsageAudit.WithKeepWarm(input.Calls, input.Sessions, input.Events);
        var digest = new DigestInput(To, From, null, UsageReckoning.Default, [], [], named, Maybe<double>.None);

        Assert.Equal(1, Assert.Single(UsageDigest.EmptyWakes(digest)).Calls);
    }
}
