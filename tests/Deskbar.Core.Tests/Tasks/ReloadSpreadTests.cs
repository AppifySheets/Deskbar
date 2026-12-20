using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Pacing step 4 (docs/superpowers/specs/2026-11-29-usage-pacing-design.md, section 6; ReloadSpread's header): what a wake
// costs, the 10%-per-15-minutes spread of cold reloads, their count against the pace's `left`, and the queue order.
public class ReloadSpreadTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    // A round k, so the points are easy to read: $2 a point.
    static readonly ReckoningRate Two = new(2m, "test");

    static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);

    static SessionLastCall Last(int minutesAgo, long prompt, string model = "claude-opus-5-5", TimeSpan? lifetime = null) =>
        new(Now.AddMinutes(-minutesAgo), prompt, model, lifetime ?? Hour);

    static readonly Guid TaskA = Guid.NewGuid();

    static AdmittedReload Admitted(string id, int minutesAgo, double points, Guid? task = null) =>
        new(id, task ?? TaskA, Now.AddMinutes(-minutesAgo), points);

    static IEnumerable<string> NoOtherSessions(Guid task) => [];

    static ReloadCost Cold(double points, long prompt = 300_000) => new(false, true, prompt, points);

    // --- the estimate --------------------------------------------------------------------------------------------------

    // The spec's example: 300K on Opus 5.5 at the hour's write price ($8 a million) is $2.40; at $2 a point, 1.2 points.
    [Fact]
    public void A_cold_reload_costs_the_prompt_at_the_write_price_over_k()
    {
        var cost = ReloadSpread.Of(Maybe.From(Last(90, 300_000)), Now, Two);

        Assert.True(cost.Cold);
        Assert.Equal(300_000, cost.Prompt);
        Assert.Equal(1.2, cost.Points, 6);
    }

    // Fable 5.2 costs twice Opus 5.5; a 5-minute cache writes at 1.25x input, not 2x.
    [Fact]
    public void The_model_and_the_cache_lifetime_set_the_write_price()
    {
        Assert.Equal(2.4, ReloadSpread.Of(Maybe.From(Last(90, 300_000, "claude-fable-5-2")), Now, Two).Points, 6);
        Assert.Equal(0.75, ReloadSpread.Of(Maybe.From(Last(10, 300_000, lifetime: FiveMinutes)), Now, Two).Points, 6);
    }

    // Inside the cache's lifetime the wake reads its cache, which the reckoning does not count.
    // Task f6fc30fc: a last call before a Claude account switch is a cold reload, however recent.
    [Fact]
    public void A_last_call_before_an_account_switch_reloads_cold()
    {
        var cost = ReloadSpread.Of(Maybe.From(Last(20, 300_000)), Now, Two, Now.AddMinutes(-10));

        Assert.True(cost.Cold);
        Assert.Equal(1.2, cost.Points, 6);
    }

    [Fact]
    public void A_warm_wake_costs_nothing()
    {
        var hourCache = ReloadSpread.Of(Maybe.From(Last(50, 300_000)), Now, Two);
        var minutesCache = ReloadSpread.Of(Maybe.From(Last(4, 300_000, lifetime: FiveMinutes)), Now, Two);

        Assert.False(hourCache.Cold);
        Assert.Equal(0, hourCache.Points);
        Assert.False(minutesCache.Cold);
    }

    // A call that wrote nothing leaves the lifetime unknown, taken as an hour.
    [Fact]
    public void An_unknown_lifetime_is_an_hour()
    {
        var last = new SessionLastCall(Now.AddMinutes(-50), 100_000, "claude-opus-5-5", null);

        Assert.False(ReloadSpread.Of(Maybe.From(last), Now, Two).Cold);
    }

    // No call in the reckoning's look-back: certainly cold, size unknown, priced as BigPrompt on Opus 5.5.
    [Fact]
    public void A_session_the_reckoning_has_not_seen_is_cold_and_priced_as_big()
    {
        var cost = ReloadSpread.Of(Maybe<SessionLastCall>.None, Now, Two);

        Assert.True(cost.Cold);
        Assert.Null(cost.Prompt);
        Assert.Equal(ReloadSpread.UnknownPrompt * 8 / 1_000_000.0 / 2, cost.Points, 6);
    }

    // --- the spread ----------------------------------------------------------------------------------------------------

    [Fact]
    public void A_cold_reload_goes_while_the_window_has_room()
    {
        var admitted = new[] { Admitted("a", 10, 4), Admitted("b", 5, 4) };

        Assert.True(ReloadSpread.WaitsUntil(admitted, Cold(2), Now).HasNoValue);
    }

    // 4 + 4 + 3 > 10: it waits until the oldest has aged out of the 15 minutes, 5 minutes on.
    [Fact]
    public void A_cold_reload_that_does_not_fit_waits_for_the_oldest_to_age_out()
    {
        var admitted = new[] { Admitted("a", 10, 4), Admitted("b", 5, 4) };

        var until = ReloadSpread.WaitsUntil(admitted, Cold(3), Now);

        Assert.Equal(Now.AddMinutes(5), until.Value);
    }

    // When the oldest alone does not free enough, it waits for as many as it takes.
    [Fact]
    public void It_waits_for_as_many_of_the_oldest_as_it_takes()
    {
        var admitted = new[] { Admitted("a", 12, 2), Admitted("b", 8, 4), Admitted("c", 1, 4) };

        Assert.Equal(Now.AddMinutes(7), ReloadSpread.WaitsUntil(admitted, Cold(5), Now).Value);
    }

    // One reload bigger than the whole share goes, alone, or it would never go.
    [Fact]
    public void A_reload_bigger_than_the_share_goes_alone()
    {
        Assert.True(ReloadSpread.WaitsUntil([], Cold(14), Now).HasNoValue);
        Assert.Equal(Now.AddMinutes(14), ReloadSpread.WaitsUntil([Admitted("a", 1, 0.5)], Cold(14), Now).Value);
    }

    // Exactly the share fits.
    [Fact]
    public void A_reload_that_fills_the_share_exactly_goes()
    {
        Assert.True(ReloadSpread.WaitsUntil([Admitted("a", 1, 7.3)], Cold(2.7), Now).HasNoValue);
    }

    // Reloads admitted 15 minutes ago or more no longer count.
    [Fact]
    public void Reloads_older_than_the_span_do_not_count()
    {
        var admitted = new[] { Admitted("a", 15, 9), Admitted("b", 20, 9) };

        Assert.Equal(0, ReloadSpread.InSpan(admitted, Now));
        Assert.True(ReloadSpread.WaitsUntil(admitted, Cold(9), Now).HasNoValue);
    }

    // Warm wakes and starts reload nothing and are never held.
    [Fact]
    public void Warm_wakes_and_starts_are_never_held()
    {
        var full = new[] { Admitted("a", 1, 10) };

        Assert.True(ReloadSpread.WaitsUntil(full, new ReloadCost(false, false, 300_000, 0), Now).HasNoValue);
        Assert.True(ReloadSpread.WaitsUntil(full, ReloadCost.Start, Now).HasNoValue);
    }

    // The 2026-11-29 morning: 21 big Opus resumes went within six minutes. At today's default k ($1.18 a point, measured
    // after the design's "about seven" was written at about $1.85) a 300K Opus reload is about 2 points, so four go each
    // quarter hour and the 21 spread over 75 minutes; no 15 minutes ever hold more than the 10 points.
    [Fact]
    public void Twenty_one_big_resumes_spread_out_and_never_pass_the_share()
    {
        var cost = ReloadSpread.Of(Maybe.From(Last(600, 300_000)), Now, UsageReckoning.Default);
        var issued = Enumerable.Range(0, 21).Aggregate(ImmutableList<AdmittedReload>.Empty, (admitted, i) =>
        {
            var last = admitted.IsEmpty ? Now : admitted[^1].At;
            var at = ReloadSpread.WaitsUntil(admitted, cost, last).GetValueOrDefault(last);
            return admitted.Add(new AdmittedReload($"s{i}", TaskA, at, cost.Points));
        });

        Assert.Equal(2.03, cost.Points, 2);
        Assert.Equal(TimeSpan.FromMinutes(75), issued[^1].At - issued[0].At);
        Assert.All(issued, reload => Assert.True(ReloadSpread.InSpan(issued.Where(r => r.At <= reload.At), reload.At) <= ReloadSpread.Share));
    }

    // --- the count against `left` ---------------------------------------------------------------------------------------

    // Counted until the reckoning shows a call of the session after its admission.
    [Fact]
    public void An_admitted_reload_counts_until_the_reckoning_sees_its_call()
    {
        var admitted = new[] { Admitted("a", 3, 2), Admitted("b", 2, 1.5) };
        var seen = new Dictionary<string, SessionLastCall>
        {
            ["a"] = Last(1, 300_000), // called after its admission: in the reckoning now
            ["b"] = Last(90, 200_000), // its last call is the old one
        };

        Assert.Equal(1.5, ReloadSpread.Unread(admitted, seen, NoOtherSessions, Now), 6);
    }

    // About half of `claude --bg --resume` calls bring the conversation back under a new id: the reload's call lands in
    // the copy, which belongs to the same task, and covers it there.
    [Fact]
    public void A_call_from_a_copy_of_the_same_task_covers_the_reload()
    {
        var otherTask = Guid.NewGuid();
        var admitted = new[] { Admitted("a", 3, 2, TaskA), Admitted("b", 3, 1.5, otherTask) };
        var seen = new Dictionary<string, SessionLastCall>
        {
            ["a"] = Last(90, 300_000),
            ["a-copy"] = Last(1, 300_000), // the resume's copy, claimed for TaskA
            ["b"] = Last(90, 200_000),
            ["stranger"] = Last(1, 100_000), // some other task's call says nothing about b
        };

        IEnumerable<string> SessionsOf(Guid task) => task == TaskA ? ["a", "a-copy"] : ["b"];

        Assert.Equal(1.5, ReloadSpread.Unread(admitted, seen, SessionsOf, Now), 6);
    }

    // A resume that never called stops counting once the span has passed.
    [Fact]
    public void An_admitted_reload_stops_counting_after_the_span()
    {
        Assert.Equal(0, ReloadSpread.Unread([Admitted("a", 16, 2)], new Dictionary<string, SessionLastCall>(), NoOtherSessions, Now));
    }

    // The pace's even sum spreads the unread reloads' points less at once, and says so; `left`, the room to the reserve
    // line, stays the meter's. 20% used, reserve 15, 4 h, 5 points an hour a session: 65 / 20 = 3.25 sessions, 3; with 26
    // points of reloads unread, 39 / 20 = 1.95, 2.
    [Fact]
    public void Unread_reloads_slow_the_sum_at_once()
    {
        var reading = new UsageReading(new UsageWindow(0.20, Now.AddHours(4), "allowed", Now), null);
        var estimate = new UsageEstimate(Now, null, UsageReckoning.Default, null, null, TimeSpan.Zero, 5, 0,
            ImmutableDictionary<string, SessionLastCall>.Empty);
        var settings = new PaceSettings(true, 5, 15, 10);

        var without = UsagePace.Target(new PaceInput(Now, reading, estimate, settings, 0, Maybe<string>.None));
        var with = UsagePace.Target(new PaceInput(Now, reading, estimate, settings, 0, Maybe<string>.None, Reloading: 26));

        Assert.Equal(3, without.Pace);
        Assert.Equal(2, with.Pace);
        Assert.Equal(65, with.Left!.Value, 3);
        Assert.Contains("less 26 of reloads not yet on the meter", with.Why);
    }

    // The reserve line does not move for the estimate: the stop must not end running turns on it (UsagePace's header).
    [Fact]
    public void Unread_reloads_do_not_put_the_window_inside_the_reserve_stop()
    {
        var reading = new UsageReading(new UsageWindow(0.80, Now.AddHours(4), "allowed", Now), null);
        var settings = new PaceSettings(true, 5, 15, 10);

        Assert.True(UsagePace.Reserve(new PaceInput(Now, reading, null, settings, 0, Maybe<string>.None, Reloading: 6)).HasNoValue);
        Assert.True(UsagePace.Reserve(new PaceInput(Now, new UsageReading(new UsageWindow(0.86, Now.AddHours(4), "allowed", Now), null),
            null, settings, 0, Maybe<string>.None, Reloading: 6)).HasValue);
    }

    // --- the queue order -----------------------------------------------------------------------------------------------

    static TaskItem Task(string title, TaskStatus status, int updatedMinutes, bool important = false) =>
        new(Guid.NewGuid(), title, Maybe<Guid>.None, status, "", Maybe<string>.None, Now.AddDays(-1),
            Now.AddMinutes(updatedMinutes), Now.AddDays(-1), [], []) { Important = important };

    // Within a status: a start, then warm before cold, then small before big, unknown size last, and only then the latest.
    [Fact]
    public void Within_a_status_a_start_goes_first_then_warm_then_small()
    {
        var items = new (TaskItem Task, ReloadCost Reload)[]
        {
            (Task("cold big, most recent", TaskStatus.InProgress, -1), new(false, true, 400_000, 3)),
            (Task("cold unknown", TaskStatus.InProgress, -2), new(false, true, null, 1)),
            (Task("cold small", TaskStatus.InProgress, -30), new(false, true, 50_000, 0.4)),
            (Task("warm big", TaskStatus.InProgress, -40), new(false, false, 400_000, 0)),
            (Task("warm small", TaskStatus.InProgress, -50), new(false, false, 20_000, 0)),
            (Task("start", TaskStatus.InProgress, -60), ReloadCost.Start),
        };

        var ordered = SessionKeeper.QueueOrder(items, item => Maybe.From(item.Task), item => item.Reload).Select(item => item.Task.Title);

        Assert.Equal(["start", "warm small", "warm big", "cold small", "cold big, most recent", "cold unknown"], ordered);
    }

    // The status and importance still come before the cost: a cheap Backlog wake never passes a task waiting on Petre.
    [Fact]
    public void Status_and_importance_still_come_before_the_cost()
    {
        var items = new (TaskItem Task, ReloadCost Reload)[]
        {
            (Task("backlog warm", TaskStatus.Backlog, -1), new(false, false, 10_000, 0)),
            (Task("progress cold", TaskStatus.InProgress, -1), new(false, true, 400_000, 3)),
            (Task("progress important cold", TaskStatus.InProgress, -1, important: true), new(false, true, 400_000, 3)),
            (Task("waiting cold", TaskStatus.WaitingOnYou, -60), new(false, true, 500_000, 4)),
        };

        var ordered = SessionKeeper.QueueOrder(items, item => Maybe.From(item.Task), item => item.Reload).Select(item => item.Task.Title);

        Assert.Equal(["waiting cold", "progress important cold", "progress cold", "backlog warm"], ordered);
    }

    // Equal cost: the most recently updated first, as before.
    [Fact]
    public void Equal_cost_falls_back_to_the_most_recently_updated()
    {
        var items = new (TaskItem Task, ReloadCost Reload)[]
        {
            (Task("older", TaskStatus.InProgress, -30), new(false, true, 100_000, 1)),
            (Task("newer", TaskStatus.InProgress, -1), new(false, true, 100_000, 1)),
        };

        var ordered = SessionKeeper.QueueOrder(items, item => Maybe.From(item.Task), item => item.Reload).Select(item => item.Task.Title);

        Assert.Equal(["newer", "older"], ordered);
    }

    [Fact]
    public void The_reason_says_how_much_was_taken_and_when_the_next_goes()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test+4", TimeSpan.FromHours(4), "test+4", "test+4");

        var reason = ReloadSpread.Reason([Admitted("a", 10, 4.5), Admitted("b", 5, 5)], Now.AddMinutes(5), Now, zone);

        Assert.Equal("cold reloads took 9.5% of the window in the last 15 minutes, 10% at most, so the next goes at 16:05", reason);
    }
}
