using Deskbar.Core.Diagnostics;

namespace Deskbar.Core.Tests.Diagnostics;

// UiStallWatch is the bookkeeping behind the UI thread's stall meter (task e40b0f5f): a probe posted at Send priority, and
// the time until it runs is how long the thread was held. These drive it with a made-up clock.
public class UiStallWatchTests
{
    static readonly DateTime T0 = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
    readonly List<string> lines = [];
    int asked;
    string runningNow = "FloatingBar.Rebuild";

    UiStallWatch Watch() => new(() => { asked++; return runningNow; }, lines.Add);

    [Fact]
    public void A_quick_answer_writes_nothing_and_asks_no_name()
    {
        var watch = Watch();
        Assert.True(watch.Tick(T0));
        Assert.False(watch.Tick(T0.AddMilliseconds(50)));
        watch.Answered(T0.AddMilliseconds(60));

        Assert.Empty(lines);
        Assert.Equal(0, asked);
        // The next tick posts again.
        Assert.True(watch.Tick(T0.AddMilliseconds(100)));
    }

    [Fact]
    public void A_late_answer_names_what_ran_at_the_threshold_not_at_the_answer()
    {
        var watch = Watch();
        watch.Tick(T0);
        watch.Tick(T0.AddMilliseconds(150));
        // By the time the probe runs, the culprit has returned; the name taken at the threshold is the one written.
        runningNow = "UiStallWatchTests probe";
        watch.Answered(T0.AddMilliseconds(400));

        Assert.Equal(["ui stall: held 400 ms by FloatingBar.Rebuild"], lines);
        Assert.Equal(1, asked);
    }

    [Fact]
    public void A_late_answer_the_watcher_never_saw_says_so_instead_of_naming_the_probe()
    {
        var watch = Watch();
        watch.Tick(T0);
        watch.Answered(T0.AddMilliseconds(120));

        Assert.Equal(["ui stall: held 120 ms by something that returned before it was named"], lines);
        Assert.Equal(0, asked);
    }

    [Fact]
    public void A_long_stall_is_written_while_it_lasts_at_1_5_30_seconds_then_every_minute()
    {
        var watch = Watch();
        watch.Tick(T0);
        Enumerable.Range(1, 200 * 20).ToList().ForEach(step => watch.Tick(T0.AddMilliseconds(50 * step)));

        Assert.Equal(
        [
            "ui stall: no answer for 1000 ms so far, running FloatingBar.Rebuild",
            "ui stall: no answer for 5000 ms so far, running FloatingBar.Rebuild",
            "ui stall: no answer for 30000 ms so far, running FloatingBar.Rebuild",
            "ui stall: no answer for 90000 ms so far, running FloatingBar.Rebuild",
            "ui stall: no answer for 150000 ms so far, running FloatingBar.Rebuild",
        ], lines);
        // Named at the threshold and again at each mark (the thread may have moved on), not per tick.
        Assert.Equal(6, asked);
    }

    [Fact]
    public void After_a_stall_the_marks_start_over()
    {
        var watch = Watch();
        watch.Tick(T0);
        watch.Tick(T0.AddSeconds(1));
        watch.Answered(T0.AddSeconds(1.2));
        lines.Clear();

        watch.Tick(T0.AddSeconds(2));
        watch.Tick(T0.AddSeconds(3));

        Assert.Equal(["ui stall: no answer for 1000 ms so far, running FloatingBar.Rebuild"], lines);
    }

    [Fact]
    public void A_stall_that_moves_on_names_both_the_current_and_the_first_culprit()
    {
        var watch = Watch();
        watch.Tick(T0);
        watch.Tick(T0.AddMilliseconds(150));
        runningNow = "ClaudeSessions.Read";
        watch.Tick(T0.AddSeconds(1));
        watch.Answered(T0.AddSeconds(1.5));

        Assert.Equal(
        [
            "ui stall: no answer for 1000 ms so far, running ClaudeSessions.Read (at 100 ms: FloatingBar.Rebuild)",
            "ui stall: held 1500 ms by FloatingBar.Rebuild",
        ], lines);
    }

    [Fact]
    public void An_abandoned_probe_writes_nothing_more_and_the_next_tick_posts_again()
    {
        var watch = Watch();
        watch.Tick(T0);
        watch.Tick(T0.AddMilliseconds(150));
        watch.Abandon();

        Assert.True(watch.Tick(T0.AddMilliseconds(200)));
        Assert.False(watch.Tick(T0.AddMilliseconds(250)));
        Assert.Empty(lines);
    }

    [Fact]
    public void A_gap_between_ticks_means_the_machine_slept_and_blames_nobody()
    {
        var watch = Watch();
        watch.Tick(T0);
        watch.Tick(T0.AddMilliseconds(50));
        // The watcher itself did not run for an hour (sleep, hibernate): the probe's age measures that, not the UI thread.
        Assert.True(watch.Tick(T0.AddHours(1)));
        watch.Answered(T0.AddHours(1).AddMilliseconds(10));

        Assert.Empty(lines);
        Assert.Equal(0, asked);
    }
}
