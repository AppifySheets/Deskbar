using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// A carry-on line says what holds it now (src/Deskbar.Core/Tasks/CarryOnWait.cs, task f60e7e6f): the reason is written
// after the line's own words and read back to file the task under the usage limit, the busy machine or a slot.
public class CarryOnWaitTests
{
    const string Cap = "10 task sessions are running, the most Deskbar runs at once";
    static readonly DateTimeOffset At = new(2026, 12, 5, 11, 30, 0, TimeSpan.Zero);

    static PaceDecision Decision(PaceMode mode, int pace) =>
        new(pace, 6, mode, "why", null, null, null, null, pace, At, At, null);

    [Fact]
    public void Line_for_puts_the_reason_after_the_carry_ons_own_words_and_takes_it_away_again()
    {
        var held = CarryOnWait.LineFor(ReserveStop.CarryOnLine, Maybe.From(Cap));
        Assert.Equal(Maybe.From($"{ReserveStop.CarryOnLine}, waits: {Cap}"), held);
        // The reason changes: the old one is replaced, not appended to.
        Assert.Equal(Maybe.From($"{ReserveStop.CarryOnLine}, waits: machine busy"), CarryOnWait.LineFor(held.Value, Maybe.From("machine busy")));
        // Nothing holds it any more: the bare words.
        Assert.Equal(Maybe.From(ReserveStop.CarryOnLine), CarryOnWait.LineFor(held.Value, Maybe<string>.None));
        Assert.Equal(Maybe.From(BusyPause.CarryOnLine), CarryOnWait.LineFor(BusyPause.CarryOnLine, Maybe<string>.None));
    }

    // Every other line is left alone: a session's own, a hold's record, a queued resume.
    [Theory]
    [InlineData("watching CI")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData(ReserveStop.Line + "Sat 15:20")]
    [InlineData(UsagePace.ResumeQueuedLine + Cap)]
    public void Line_for_leaves_any_other_line_alone(string? line)
    {
        Assert.Equal(Maybe<string>.None, CarryOnWait.LineFor(line, Maybe.From(Cap)));
        Assert.Equal(Maybe<CarryOnHold>.None, CarryOnWait.HoldOf(line));
    }

    [Theory]
    [InlineData(ReserveStop.CarryOnLine + ", waits: usage pace allows 1 session now, 6 at most", CarryOnHold.Usage)]
    [InlineData(ReserveStop.CarryOnLine + ", waits: usage held (reload-storm) until 20:36", CarryOnHold.Usage)]
    [InlineData(ReserveStop.CarryOnLine + ", waits: usage reserve until the 15:20 reset", CarryOnHold.Usage)]
    [InlineData(BusyPause.CarryOnLine + ", waits: week reserve until Sat 03:00", CarryOnHold.Usage)]
    [InlineData(ReserveStop.CarryOnLine + ", waits: machine busy", CarryOnHold.Machine)]
    [InlineData(BusyPause.CarryOnLine + ", waits: machine busy", CarryOnHold.Machine)]
    [InlineData(ReserveStop.CarryOnLine + ", waits: " + Cap, CarryOnHold.Turn)]
    [InlineData(ReserveStop.CarryOnLine + ", waits: 3 starts and resumes go first", CarryOnHold.Turn)]
    // The bare words: the hold that ended is over and nothing else holds it, so it only waits its turn in line.
    [InlineData(ReserveStop.CarryOnLine, CarryOnHold.Turn)]
    [InlineData(BusyPause.CarryOnLine, CarryOnHold.Turn)]
    public void Hold_of_reads_what_holds_the_carry_on_from_its_reason(string line, CarryOnHold hold)
    {
        Assert.Equal(Maybe.From(hold), CarryOnWait.HoldOf(line));
        Assert.True(CarryOnWait.HeldBy(line, hold));
    }

    // Every usage reason UsagePace writes counts as one: a new wording there that IsUsageReason misses would file a
    // usage-held carry-on under "Waiting for a slot".
    [Theory]
    [InlineData(PaceMode.Held)]
    [InlineData(PaceMode.Reserve)]
    [InlineData(PaceMode.WeekReserve)]
    [InlineData(PaceMode.Even)]
    [InlineData(PaceMode.WeekLine)]
    public void Each_usage_reason_of_the_pace_reads_as_a_usage_hold(PaceMode mode)
    {
        var reason = UsagePace.QueuedReason(Decision(mode, 1), Maybe<DateTimeOffset>.None, TimeZoneInfo.Utc);
        Assert.Equal(Maybe.From(CarryOnHold.Usage), CarryOnWait.HoldOf(CarryOnWait.LineFor(ReserveStop.CarryOnLine, Maybe.From(reason)).Value));
    }

    [Fact]
    public void The_busy_machines_reason_reads_as_the_machine()
    {
        var reason = UsagePace.QueuedReason(Decision(PaceMode.Busy, 0), Maybe<DateTimeOffset>.None, TimeZoneInfo.Utc);
        Assert.Equal(Maybe.From(CarryOnHold.Machine), CarryOnWait.HoldOf(CarryOnWait.LineFor(BusyPause.CarryOnLine, Maybe.From(reason)).Value));
    }
}
