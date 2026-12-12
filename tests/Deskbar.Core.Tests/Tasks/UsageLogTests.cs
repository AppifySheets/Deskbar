using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The usage log (UsageLog.cs; docs/superpowers/specs/2026-12-01-usage-log-design.md): every usage and throttling decision
// writes one line, kept 14 days in usage.log, and `usage log` prints them. These tests cover the pure half (names, the
// line format, pruning, the filters and spans, the words of the hold) and the waits diff, then the file itself in a
// scratch folder of each test's own.
public sealed class UsageLogTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "deskbar-usage-log-" + Guid.NewGuid().ToString("N"));
    DateTimeOffset clock = new(2026, 11, 30, 16, 0, 0, TimeSpan.Zero);
    static readonly Guid Task = Guid.Parse("3206e543-0be4-4b56-bba8-3a6d43b3d5c7");
    static readonly Guid Other = Guid.Parse("baf83d68-1551-40aa-a97d-a388fcffc76f");
    // UTC+4, so 16:00 UTC reads as 20:00 local.
    static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test+4", TimeSpan.FromHours(4), "test+4", "test+4");

    string FilePath => Path.Combine(folder, UsageLog.FileName);
    UsageLog Log() => new(FilePath, () => clock);

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    UsageEvent At(int minutes, UsageEventKind kind, Maybe<Guid> task, string text = "words") =>
        new(clock.AddMinutes(minutes), kind, task, text);

    // The file and the command write names, never the enum's numbers: every kind needs a distinct name that reads back,
    // or its first line would throw and a name that does not read back would lose the line at the next start.
    [Fact]
    public void Every_kind_has_a_name_that_reads_back()
    {
        var kinds = Enum.GetValues<UsageEventKind>();

        Assert.All(kinds, kind => Assert.Equal(kind, UsageEvents.KindNamed(UsageEvents.Name(kind)).Value));
        Assert.Equal(kinds.Length, UsageEvents.KindNames.Distinct().Count());
        Assert.Equal("keep-warm", UsageEvents.Name(UsageEventKind.KeepWarm));
        Assert.Equal(UsageEventKind.KeepWarm, UsageEvents.KindNamed("Keep-Warm").Value);
        Assert.True(UsageEvents.KindNamed("nonsense").HasNoValue);
    }

    // A line round-trips through the file, a task or none, and words with tabs and line breaks cannot break the line.
    [Fact]
    public void A_line_reads_back_as_its_event()
    {
        var withTask = At(0, UsageEventKind.Waits, Maybe.From(Task), "Search waits: queued\tby the\r\nusage pace");
        var withoutTask = At(1, UsageEventKind.Hold, Maybe<Guid>.None, "Hold on for fast-burn");

        var back = UsageEvents.Read([UsageEvents.Line(withTask), UsageEvents.Line(withoutTask)]);

        Assert.Equal([withTask with { Text = "Search waits: queued by the usage pace" }, withoutTask], back);
        Assert.DoesNotContain('\n', UsageEvents.Line(withTask));
    }

    // A line cut short by a crash, edited by hand, or of a kind a later build added is skipped, never fatal.
    [Theory]
    [InlineData("")]
    [InlineData("2026-11-30T16:00:00.0000000+00:00\thold")]
    [InlineData("not a time\thold\t-\twords")]
    [InlineData("2026-11-30T16:00:00.0000000+00:00\tsomething-new\t-\twords")]
    [InlineData("2026-11-30T16:00:00.0000000+00:00\thold\tnot-a-guid\twords")]
    public void A_line_that_is_not_an_event_is_skipped(string line) =>
        Assert.True(UsageEvents.Parse(line).HasNoValue);

    [Fact]
    public void Lines_older_than_fourteen_days_are_not_kept()
    {
        var events = new[]
        {
            At(-(int)TimeSpan.FromDays(14).TotalMinutes - 1, UsageEventKind.Reading, Maybe<Guid>.None, "old"),
            At(-(int)TimeSpan.FromDays(13).TotalMinutes, UsageEventKind.Reading, Maybe<Guid>.None, "kept"),
        };

        Assert.Equal(["kept"], UsageEvents.Kept(events, clock).Select(entry => entry.Text));
    }

    // `usage log` keeps the span, one task and one kind when given, and prints oldest first even when a wake arrived late.
    [Fact]
    public void Select_filters_by_span_task_and_kind_oldest_first()
    {
        var events = new[]
        {
            At(-10, UsageEventKind.Waits, Maybe.From(Task), "late wake order"),
            At(-30, UsageEventKind.Waits, Maybe.From(Task), "first"),
            At(-20, UsageEventKind.Hold, Maybe<Guid>.None, "hold"),
            At(-15, UsageEventKind.Waits, Maybe.From(Other), "other task"),
            At(-200, UsageEventKind.Waits, Maybe.From(Task), "too old"),
        };
        var from = clock.AddHours(-2);

        Assert.Equal(["first", "hold", "other task", "late wake order"],
            UsageEvents.Select(events, from, Maybe<Guid>.None, Maybe<UsageEventKind>.None).Select(e => e.Text));
        Assert.Equal(["first", "late wake order"],
            UsageEvents.Select(events, from, Maybe.From(Task), Maybe<UsageEventKind>.None).Select(e => e.Text));
        Assert.Equal(["hold"],
            UsageEvents.Select(events, from, Maybe<Guid>.None, Maybe.From(UsageEventKind.Hold)).Select(e => e.Text));
    }

    [Theory]
    [InlineData("30m", 30)]
    [InlineData("2h", 120)]
    [InlineData("1d", 1440)]
    [InlineData(" 1.5H ", 90)]
    [InlineData("45", 45)]
    public void Since_takes_minutes_hours_or_days(string text, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), UsageEvents.Span(text).Value);

    // Past the 14 days kept is the 14 days: "1000000d" or "1e300d" overflowed a TimeSpan or a date before.
    [Theory]
    [InlineData("1000000d")]
    [InlineData("1e300d")]
    [InlineData("15d")]
    public void Since_past_what_is_kept_is_what_is_kept(string text) =>
        Assert.Equal(UsageEvents.KeptFor, UsageEvents.Span(text).Value);

    [Theory]
    [InlineData("")]
    [InlineData("h")]
    [InlineData("0m")]
    [InlineData("-2h")]
    [InlineData("soon")]
    public void Since_refuses_what_is_not_a_span(string text) => Assert.True(UsageEvents.Span(text).IsFailure);

    // Local time to the second; a day other than today's is named, so a two-day listing does not read as one day.
    [Fact]
    public void Show_prints_local_time_and_names_another_day()
    {
        var today = At(0, UsageEventKind.Hold, Maybe<Guid>.None, "Hold on");
        var yesterday = today with { At = clock.AddDays(-1) };

        Assert.Equal("20:00:00  hold       Hold on", UsageEvents.Show(today, clock, Zone));
        Assert.Equal("Sun 29 Nov 20:00:00  hold       Hold on", UsageEvents.Show(yesterday, clock, Zone));
    }

    // The "20:36" story: the hold's end moves on every 30-second check while fast burn stays tripped. A move is logged
    // only once it is five minutes past the end last logged, so the log says why without a line every 30 seconds.
    [Fact]
    public void The_hold_end_is_logged_again_only_after_moving_five_minutes()
    {
        var trip = new UsageTrip(clock, "fast-burn", "15.1 points in 15 minutes");
        var logged = new UsageHold([trip], clock).EndsAt;

        // Still tripped at this check (LastTripped is now): only a move of five minutes or more is said.
        Assert.False(UsageEvents.HoldMoved(logged, new UsageHold([trip], clock.AddMinutes(4.5)), clock.AddMinutes(4.5)));
        Assert.True(UsageEvents.HoldMoved(logged, new UsageHold([trip], clock.AddMinutes(5)), clock.AddMinutes(5)));
        // Stopped moving at an end not yet said (20:32 logged, 20:36 now, nothing tripped this check): said once.
        var stopped = new UsageHold([trip], clock.AddMinutes(4));
        Assert.True(UsageEvents.HoldMoved(logged, stopped, clock.AddMinutes(4.5)));
        Assert.False(UsageEvents.HoldMoved(stopped.EndsAt, stopped, clock.AddMinutes(5)));
    }

    [Fact]
    public void The_hold_lines_name_the_signal_and_the_times()
    {
        var trip = new UsageTrip(clock, "fast-burn", "15.1 points in 15 minutes");
        var hold = new UsageHold([trip], clock.AddMinutes(6));

        Assert.StartsWith("Hold on for fast-burn: Deskbar's own starts, resumes and messages wait until 20:36.",
            UsageEvents.HoldStarted(Maybe<UsageHold>.None, hold, Zone));
        Assert.StartsWith("Hold now also for reload-storm:",
            UsageEvents.HoldStarted(Maybe.From(hold), hold with { Trips = [trip, trip with { Signal = "reload-storm" }] }, Zone));
        Assert.Equal("Hold moved to 20:36: fast-burn last tripped at 20:06, and it lets go 30 minutes after the last trip",
            UsageEvents.HoldMovedTo(hold, Zone));
        Assert.Equal("Hold off (quiet): it held for fast-burn from 20:00, last tripped at 20:06, 36 minutes in all",
            UsageEvents.HoldEnded(hold, "quiet", clock.AddMinutes(36), Zone));
    }

    [Fact]
    public void A_held_message_counts_the_messages_waiting()
    {
        Assert.Equal("The manager's comment to Search waits for a free slot under the usage pace (1 message waits)",
            UsageEvents.MessageHeld("the manager's comment", "Search", 1));
        Assert.Equal("The manager's comment to Search goes after 12 min, a slot is free",
            UsageEvents.MessageGoes("the manager's comment", "Search", TimeSpan.FromMinutes(12)));
        Assert.Equal("A watch nudge to Search goes after 9 min into the turn its session is in",
            UsageEvents.MessageGoesIntoTurn("a watch nudge", "Search", TimeSpan.FromMinutes(9)));
    }

    // The waiting line under the alarm names what holds it, so "until 20:36" carries its why.
    [Fact]
    public void A_held_waiting_line_names_the_signal()
    {
        var held = new PaceDecision(0, 6, PaceMode.Held, "the usage alarm holds", null, null, null, null, 0, clock, clock, null);

        Assert.Equal("usage alarm (fast-burn) until 20:36",
            UsagePace.QueuedReason(held, Maybe.From(clock.AddMinutes(36)), Zone, Maybe.From("fast-burn")));
    }

    // WAITS AND GOES: one diff of the open tasks' status lines per poll.
    static readonly IReadOnlyList<string> Prefixes = ["Waits to resume:", "Stopped at the reserve:"];

    static IReadOnlyDictionary<Guid, (string Line, string Title)> Lines(params (Guid Id, string Line)[] lines) =>
        lines.ToDictionary(item => item.Id, item => (item.Line, item.Id == Task ? "Usage log" : "Other"));

    [Fact]
    public void A_task_that_takes_a_waiting_line_waits_and_goes_when_it_leaves()
    {
        var (waiting, first) = UsageWaits.Step(ImmutableDictionary<Guid, UsageWait>.Empty,
            Lines((Task, "Waits to resume: usage held until 20:36"), (Other, "Building the PR")), Prefixes, clock);

        Assert.Equal(["Usage log waits: Waits to resume: usage held until 20:36"], first.Select(e => e.Text));
        Assert.Equal(UsageEventKind.Waits, first.Single().Kind);
        Assert.Equal(Maybe.From(Task), first.Single().TaskId);

        var (after, second) = UsageWaits.Step(waiting, Lines((Task, "Resumed"), (Other, "Building the PR")), Prefixes,
            clock.AddMinutes(36));

        Assert.Empty(after);
        Assert.Equal(["Usage log goes after 36 min waiting (Waits to resume: usage held until 20:36)"], second.Select(e => e.Text));
        Assert.Equal(UsageEventKind.Goes, second.Single().Kind);
    }

    // A line that only changes its words ("until 20:36" to "until 20:41") is the same wait, not a new line in the log.
    [Fact]
    public void A_waiting_line_that_changes_only_its_words_is_not_logged_again()
    {
        var (waiting, _) = UsageWaits.Step(ImmutableDictionary<Guid, UsageWait>.Empty,
            Lines((Task, "Waits to resume: usage held until 20:36")), Prefixes, clock);

        var (after, events) = UsageWaits.Step(waiting, Lines((Task, "Waits to resume: usage held until 20:41")), Prefixes,
            clock.AddMinutes(1));

        Assert.Empty(events);
        Assert.Equal(clock, after[Task].Since);
    }

    // A line that changes prefix (held, then stopped at the reserve) is a new wait: one "waits" line saying where it is now.
    [Fact]
    public void A_waiting_line_that_changes_prefix_is_a_new_wait()
    {
        var (waiting, _) = UsageWaits.Step(ImmutableDictionary<Guid, UsageWait>.Empty,
            Lines((Task, "Waits to resume: usage held")), Prefixes, clock);

        var (after, events) = UsageWaits.Step(waiting, Lines((Task, "Stopped at the reserve: 85%")), Prefixes,
            clock.AddMinutes(2));

        Assert.Equal(["Usage log waits: Stopped at the reserve: 85%"], events.Select(e => e.Text));
        Assert.Equal("Stopped at the reserve:", after[Task].Prefix);
    }

    // A task gone from the open ones (closed or deleted) goes too, under the title it had.
    [Fact]
    public void A_waiting_task_that_closes_goes()
    {
        var (waiting, _) = UsageWaits.Step(ImmutableDictionary<Guid, UsageWait>.Empty,
            Lines((Task, "Waits to resume: usage held")), Prefixes, clock);

        var (after, events) = UsageWaits.Step(waiting, Lines(), Prefixes, clock.AddSeconds(20));

        Assert.Empty(after);
        Assert.Equal(["Usage log goes after under a minute waiting (Waits to resume: usage held)"], events.Select(e => e.Text));
    }

    // After a restart a wait still under way is dated from its last "waits" line, so its "goes" line says the whole wait;
    // one whose last line was "goes" (an older wait that ended) starts from the first poll.
    [Fact]
    public void A_wait_across_a_restart_keeps_its_first_time()
    {
        var (seen, _) = UsageWaits.Step(ImmutableDictionary<Guid, UsageWait>.Empty,
            Lines((Task, "Waits to resume: usage held"), (Other, "Waits to resume: usage held")), Prefixes, clock);
        var logged = new[]
        {
            At(-40, UsageEventKind.Waits, Maybe.From(Task)),
            At(-50, UsageEventKind.Waits, Maybe.From(Other)),
            At(-45, UsageEventKind.Goes, Maybe.From(Other)),
        };

        var seeded = UsageWaits.Seeded(seen, logged);

        Assert.Equal(clock.AddMinutes(-40), seeded[Task].Since);
        Assert.Equal(clock, seeded[Other].Since);
    }

    // THE FILE: appended as events come, read back at the next start, old lines dropped then.
    [Fact]
    public void Events_survive_a_restart()
    {
        var log = Log();
        log.Record(UsageEventKind.Hold, Maybe<Guid>.None, "Hold on for fast-burn");
        log.Record(UsageEventKind.Waits, Maybe.From(Task), "Usage log waits:\nqueued");

        var back = Log().Events;

        Assert.Equal(["Hold on for fast-burn", "Usage log waits: queued"], back.Select(e => e.Text));
        Assert.Equal(Maybe.From(Task), back[1].TaskId);
    }

    [Fact]
    public void A_restart_drops_lines_past_fourteen_days_from_the_file()
    {
        Log().Record(UsageEventKind.Reading, Maybe<Guid>.None, "old reading");
        clock = clock.AddDays(15);
        Log().Record(UsageEventKind.Reading, Maybe<Guid>.None, "new reading");

        Assert.Equal(["new reading"], Log().Events.Select(e => e.Text));
        Assert.Single(File.ReadAllLines(FilePath));
    }

    // A file that cannot be read starts the log empty; the decision being recorded never fails for it.
    [Fact]
    public void An_unreadable_line_in_the_file_is_dropped_not_fatal()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllLines(FilePath, ["garbage", UsageEvents.Line(At(0, UsageEventKind.Hold, Maybe<Guid>.None, "kept"))]);

        Assert.Equal(["kept"], Log().Events.Select(e => e.Text));
        Assert.Single(File.ReadAllLines(FilePath));
    }
}
