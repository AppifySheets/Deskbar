using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The usage audit's rules (UsageAudits; docs/superpowers/specs/2026-12-07-usage-audit-design.md): the range it covers, the
// task it lands on, and the explainer's brief. Times are UTC here, so they read as written.
public sealed class UsageAuditsTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 7, 19, 30, 0, TimeSpan.Zero);
    static readonly TimeZoneInfo Zone = TimeZoneInfo.Utc;

    static UsageEvent Reading(DateTimeOffset at, string text) => new(at, UsageEventKind.Reading, Maybe<Guid>.None, text);

    static TaskItem Task(string title, TaskStatus status = TaskStatus.InProgress) =>
        new(Guid.NewGuid(), title, Maybe<Guid>.None, status, "", Maybe<string>.None, Now, Now, Now, [], []);

    static AuditRange CurrentWindow => UsageAudits.Current(new UsageWindow(0.23, Now.AddHours(1), "allowed", Now), Now);

    [Fact]
    public void The_current_window_runs_from_five_hours_before_its_reset_to_now()
    {
        Assert.Equal(new AuditRange(Now.AddHours(-4), Now, true), CurrentWindow);
    }

    [Fact]
    public void Without_a_live_reading_the_five_hours_before_now_stand_in()
    {
        Assert.Equal(new AuditRange(Now.AddHours(-5), Now, false), UsageAudits.Current(null, Now));
        Assert.Equal(new AuditRange(Now.AddHours(-5), Now, false),
            UsageAudits.Current(new UsageWindow(0.9, Now.AddMinutes(-1), "allowed", Now.AddHours(-1)), Now));
    }

    [Fact]
    public void The_previous_window_ends_at_the_reset_its_last_reading_named()
    {
        var events = new[]
        {
            Reading(Now.AddHours(-6), "Read 40% of the five-hour window (resets 15:10), week 60%"),
            Reading(Now.AddHours(-4.5), "Read 91% of the five-hour window (resets 15:10), week 66%"),
        };

        var previous = UsageAudits.Previous(CurrentWindow, events, Zone);

        Assert.Equal(new AuditRange(new DateTimeOffset(2026, 12, 7, 10, 10, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 7, 15, 10, 0, TimeSpan.Zero), true), previous);
    }

    [Fact]
    public void Just_after_a_reset_the_previous_window_is_the_one_that_ended()
    {
        // Read last at 18:50 for a window resetting at 19:10; clicked at 19:30, before anything read the new window.
        var ended = new UsageWindow(0.91, Now.AddMinutes(-20), "allowed", Now.AddMinutes(-40));
        var current = UsageAudits.Current(ended, Now);

        Assert.False(current.WholeWindow);
        Assert.Equal(new AuditRange(Now.AddMinutes(-20).AddHours(-5), Now.AddMinutes(-20), true), UsageAudits.Previous(current, [], Zone, ended));
        // A reading from days ago names no window anybody is asking about: the five hours before stand in.
        var stale = new UsageWindow(0.5, Now.AddDays(-2), "allowed", Now.AddDays(-2));
        Assert.False(UsageAudits.Previous(UsageAudits.Current(stale, Now), [], Zone, stale).WholeWindow);
    }

    [Fact]
    public void A_reset_past_midnight_is_the_next_day()
    {
        var late = Reading(new DateTimeOffset(2026, 12, 6, 23, 0, 0, TimeSpan.Zero), "Read 40% of the five-hour window (resets 01:00)");

        Assert.Equal(new DateTimeOffset(2026, 12, 7, 1, 0, 0, TimeSpan.Zero), UsageAudits.ResetOf(late, Zone).Value);
    }

    [Fact]
    public void Without_a_reading_before_it_the_previous_window_is_the_five_hours_before()
    {
        var previous = UsageAudits.Previous(CurrentWindow, [], Zone);

        Assert.Equal(new AuditRange(Now.AddHours(-9), Now.AddHours(-4), false), previous);
    }

    [Theory]
    [InlineData(new string[0], "15:30", "19:30", true)]
    [InlineData(new[] { "previous" }, "05:00", "10:00", true)]
    [InlineData(new[] { "16:00", "18:00" }, "16:00", "18:00", false)]
    public void The_pipe_words_pick_the_range(string[] words, string from, string to, bool whole)
    {
        var previous = new AuditRange(Now.AddHours(-14.5), Now.AddHours(-9.5), true);

        var range = UsageAudits.Parse(words, CurrentWindow, () => previous, Now, Zone).Value;

        Assert.Equal((from, to, whole), (range.From.ToString("HH:mm"), range.To.ToString("HH:mm"), range.WholeWindow));
    }

    [Fact]
    public void A_start_later_than_the_end_is_yesterdays_and_an_end_past_now_is_now()
    {
        var range = UsageAudits.Parse(["18:00", "23:00"], CurrentWindow, () => CurrentWindow, Now, Zone).Value;
        Assert.Equal(Now, range.To);
        // A range that starts after now has nothing in it.
        Assert.True(UsageAudits.Parse(["22:00", "23:00"], CurrentWindow, () => CurrentWindow, Now, Zone).IsFailure);

        var overnight = UsageAudits.Parse(["23:00", "02:00"], CurrentWindow, () => CurrentWindow, Now, Zone).Value;
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 23, 0, 0, TimeSpan.Zero), overnight.From);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero), overnight.To);
    }

    [Fact]
    public void Dates_pick_any_day()
    {
        var range = UsageAudits.Parse(["2026-12-01", "16:00", "2026-12-01", "21:00"], CurrentWindow, () => CurrentWindow, Now, Zone).Value;

        Assert.Equal(new AuditRange(new DateTimeOffset(2026, 12, 1, 16, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 1, 21, 0, 0, TimeSpan.Zero), false), range);
    }

    [Theory]
    [InlineData("yesterday")]
    [InlineData("16:00")]
    [InlineData("25:00", "26:00")]
    public void Anything_else_is_refused_with_the_usage(params string[] words)
    {
        var refused = UsageAudits.Parse(words, CurrentWindow, () => CurrentWindow, Now, Zone);

        Assert.True(refused.IsFailure);
        Assert.Contains("usage audit", refused.Error);
    }

    [Fact]
    public void The_title_names_the_range_and_another_days_date()
    {
        Assert.Equal("Usage audit 15:30 to 19:30", UsageAudits.Title(CurrentWindow, Now, Zone));
        Assert.Equal("Usage audit 12-01 16:00 to 21:00",
            UsageAudits.Title(new AuditRange(new DateTimeOffset(2026, 12, 1, 16, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 1, 21, 0, 0, TimeSpan.Zero), false), Now, Zone));
    }

    [Fact]
    public void A_second_audit_of_the_same_window_finds_its_open_task()
    {
        var open = Task("Usage audit 15:30 to 18:00");
        var closed = Task("Usage audit 10:10 to 15:10", TaskStatus.Closed);
        var board = new TaskBoard([open, closed]);
        var past = new[]
        {
            new UsageAuditRecord(open.Id, CurrentWindow.From, Now.AddHours(-1.5), Now.AddHours(-1.5)),
            new UsageAuditRecord(closed.Id, Now.AddHours(-9.3), Now.AddHours(-4.3), Now.AddHours(-2)),
        };

        Assert.Equal(open.Id, UsageAudits.SameWindowTask(past, board, CurrentWindow).Value);
        // A closed task's window starts a new task, and so does any range picked by hand.
        Assert.True(UsageAudits.SameWindowTask(past, board, new AuditRange(Now.AddHours(-9.3), Now.AddHours(-4.3), true)).HasNoValue);
        Assert.True(UsageAudits.SameWindowTask(past, board, CurrentWindow with { WholeWindow = false }).HasNoValue);
        Assert.Equal(open.Id, UsageAudits.Newest(past, board).Value);
        // A hand-picked range that happens to start with the window never takes the window's audits.
        var handPicked = new[] { new UsageAuditRecord(open.Id, CurrentWindow.From, Now.AddHours(-3), Now.AddHours(-1), WholeWindow: false) };
        Assert.True(UsageAudits.SameWindowTask(handPicked, board, CurrentWindow).HasNoValue);
    }

    [Fact]
    public void Records_are_kept_fourteen_days()
    {
        var past = new[]
        {
            new UsageAuditRecord(Guid.NewGuid(), Now, Now, Now.AddDays(-13)),
            new UsageAuditRecord(Guid.NewGuid(), Now, Now, Now.AddDays(-15)),
        };

        Assert.Single(UsageAudits.Kept(past, Now));
    }

    [Fact]
    public void The_explainer_reads_the_table_and_ends_with_a_question()
    {
        var task = Task("Usage audit 15:30 to 19:30");

        var brief = UsageAudits.ExplainerBrief(task, "C:/x/deskbar.cmd");

        Assert.Contains($"C:/x/deskbar.cmd task show {task.Id.ToString()[..8]}", brief);
        Assert.Contains("task ask - --session <id>", brief);
        Assert.Contains("--options", brief);
        Assert.Contains("Then stop.", brief);
        Assert.DoesNotContain("—", brief);
    }
}
