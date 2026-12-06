using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Task 57d6d241: `task costs --window` and `task costs --since <time>`, what each session spent in the five-hour limit
// window or since a time (SpentSinceCosts), from the calls the usage reckoning holds.
public sealed class SpentSinceTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 6, 15, 0, 0, TimeSpan.Zero);

    // When a transcript was made, for the sessions that are no copy of another.
    static readonly DateTimeOffset Made = Now.AddDays(-1);

    static UsageCall Call(string key, DateTimeOffset at, long written = 1000, long read = 10_000, long output = 100) =>
        new(key, at, "claude-opus-5-5", 2, 0, written, read, output, false);

    static UsageWindow Reading(DateTimeOffset resetsAt, double utilization = 0.64) =>
        new(utilization, resetsAt, "allowed", resetsAt.AddHours(-1));

    // One task that session s1 joined four hours ago.
    static (TaskBoard Board, Guid Task) OneTask()
    {
        var made = TaskBoard.Empty.Create("Cost window", Maybe<Guid>.None,
            new TaskSession("s1", @"C:\repos\x", Now.AddHours(-4), Maybe<DateTimeOffset>.None), Now.AddHours(-4), Guid.NewGuid()).Value;
        return (made.Board, made.Task.Id);
    }

    [Fact]
    public void A_reading_that_has_not_reset_gives_the_exact_window_start()
    {
        var start = SpentSinceCosts.WindowStart(Reading(Now.AddHours(2)), Now, []);

        Assert.Equal((Now.AddHours(-3), false), start);
    }

    [Fact]
    public void After_a_reset_the_window_opens_at_the_first_call_after_it()
    {
        // The reading's window ended at 12:00; the next call, at 12:20, opened the window running now.
        var calls = new[] { Call("a", Now.AddHours(-3.5)), Call("b", Now.AddMinutes(-160)), Call("c", Now.AddMinutes(-10)) };

        var start = SpentSinceCosts.WindowStart(Reading(Now.AddHours(-3)), Now, calls);

        Assert.Equal((Now.AddMinutes(-160), true), start);
    }

    [Fact]
    public void A_window_that_ended_too_steps_on_to_the_next_one()
    {
        // Reset at 06:00; a call at 07:00 opened a window that ended at 12:00; the call at 13:00 opened the current one.
        var calls = new[] { Call("a", Now.AddHours(-8)), Call("b", Now.AddHours(-6)), Call("c", Now.AddHours(-2)) };

        var start = SpentSinceCosts.WindowStart(Reading(Now.AddHours(-9)), Now, calls);

        Assert.Equal((Now.AddHours(-2), true), start);
    }

    [Fact]
    public void Calls_are_split_by_task_and_a_session_on_no_task_still_counts()
    {
        var (board, task) = OneTask();
        var held = new Dictionary<string, SessionCalls>
        {
            ["s1"] = new("E--repos-x", Made, [Call("one", Now.AddHours(-2)), Call("two", Now.AddHours(-1), written: 100_000)]),
            ["manager"] = new("C--Users-me-AppData-Roaming-Deskbar-manager", Made, [Call("three", Now.AddMinutes(-30))]),
        };

        var parts = SpentSinceCosts.Parts(board.Tasks, held, Now.AddHours(-3));

        Assert.Equal(["s1", "manager"], parts.Select(p => p.Session));
        Assert.Equal(Maybe.From(task), parts[0].Task);
        Assert.Equal(2, parts[0].Calls);
        Assert.Equal(Now.AddHours(-2), parts[0].First);
        Assert.Equal(Now.AddHours(-1), parts[0].Last);
        Assert.True(parts[1].Task.HasNoValue);
        Assert.Equal("C--Users-me-AppData-Roaming-Deskbar-manager", parts[1].Project);
    }

    [Fact]
    public void Calls_before_the_period_are_left_out_and_a_shared_call_counts_once()
    {
        var (board, _) = OneTask();
        // Two sessions made at the same moment list "shared": it counts for s1, whose first call came first.
        var held = new Dictionary<string, SessionCalls>
        {
            ["fork"] = new("p", Made, [Call("shared", Now.AddHours(-2)), Call("own", Now.AddMinutes(-5))]),
            ["s1"] = new("p", Made, [Call("old", Now.AddHours(-5)), Call("early", Now.AddHours(-2.5)), Call("shared", Now.AddHours(-2))]),
        };

        var parts = SpentSinceCosts.Parts(board.Tasks, held, Now.AddHours(-3));

        Assert.Equal(2, parts.Single(p => p.Session == "s1").Calls);
        Assert.Equal(1, parts.Single(p => p.Session == "fork").Calls);
        Assert.Equal(3, parts.Sum(p => p.Calls));
    }

    [Fact]
    public void A_copy_that_repeats_its_parents_calls_at_the_same_times_leaves_them_to_the_parent()
    {
        var (board, task) = OneTask();
        // A fork taken an hour ago repeats s1's lines with their keys and times, so both sessions' first call in the period
        // is the same instant. The fork's id sorts before "s1", so the id alone would hand it s1's calls.
        var parent = new[] { Call("a", Now.AddHours(-2.5)), Call("b", Now.AddHours(-2)) };
        var held = new Dictionary<string, SessionCalls>
        {
            ["0-fork"] = new("p", Now.AddHours(-1), [.. parent, Call("own", Now.AddMinutes(-5))]),
            ["s1"] = new("p", Made, parent),
        };

        var parts = SpentSinceCosts.Parts(board.Tasks, held, Now.AddHours(-3));

        Assert.Equal(2, parts.Single(p => p.Session == "s1").Calls);
        Assert.Equal(Maybe.From(task), parts.Single(p => p.Session == "s1").Task);
        Assert.Equal(1, parts.Single(p => p.Session == "0-fork").Calls);
    }

    [Fact]
    public void The_window_is_measured_from_its_start_and_a_time_before_the_held_calls_is_refused()
    {
        var (board, _) = OneTask();
        var held = new Dictionary<string, SessionCalls>
        {
            ["s1"] = new("p", Made, [Call("before", Now.AddHours(-3.5)), Call("inside", Now.AddHours(-1))]),
        };
        var heldSince = Now.AddHours(-4);

        var window = SpentSinceCosts.Of(board.Tasks, held, heldSince, Now, Reading(Now.AddHours(2)), Now, Maybe<DateTimeOffset>.None).Value;

        Assert.True(window.Window);
        Assert.False(window.EstimatedStart);
        Assert.Equal(Now.AddHours(-3), window.Since);
        Assert.Equal(1, window.Calls);

        var since = SpentSinceCosts.Of(board.Tasks, held, heldSince, Now, null, Now, Now.AddHours(-3.75)).Value;
        Assert.False(since.Window);
        Assert.Equal(2, since.Calls);

        Assert.True(SpentSinceCosts.Of(board.Tasks, held, heldSince, Now, null, Now, Now.AddHours(-5)).IsFailure);
    }

    [Fact]
    public void Since_takes_a_clock_time_a_length_back_or_a_date_and_time()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Plus4", TimeSpan.FromHours(4), "Plus4", "Plus4");
        // Now is 19:00 in the zone.
        Assert.Equal(Now.AddHours(-2), SpentSinceCosts.ParseSince("17:00", Now, zone).Value);
        // A clock time still to come today means yesterday's.
        Assert.Equal(Now.AddHours(-22), SpentSinceCosts.ParseSince("21:00", Now, zone).Value);
        Assert.Equal(Now.AddHours(-2).AddSeconds(-30), SpentSinceCosts.ParseSince("16:59:30", Now, zone).Value);
        Assert.Equal(Now.AddHours(-2), SpentSinceCosts.ParseSince("2026-12-06T10:00-03:00", Now, zone).Value);
        Assert.Equal(Now.AddMinutes(-90), SpentSinceCosts.ParseSince("90m", Now, zone).Value);
        Assert.Equal(Now.AddHours(-2), SpentSinceCosts.ParseSince("2h", Now, zone).Value);
        Assert.Equal(Now.AddHours(-2), SpentSinceCosts.ParseSince("2026-12-06T13:00Z", Now, zone).Value);
        Assert.Equal(Now.AddHours(-2), SpentSinceCosts.ParseSince("2026-12-06T17:00", Now, zone).Value);

        Assert.True(SpentSinceCosts.ParseSince("2026-12-07T09:00Z", Now, zone).IsFailure);
        Assert.True(SpentSinceCosts.ParseSince("25:00", Now, zone).IsFailure);
        Assert.True(SpentSinceCosts.ParseSince("lunch", Now, zone).IsFailure);
    }
}
