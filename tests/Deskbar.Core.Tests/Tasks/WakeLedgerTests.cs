using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The wake ledger (WakeLedger and WakeLog; section 1 of docs/superpowers/specs/2026-11-29-usage-watch-design.md): every
// road that wakes a session records why, a turn takes the entry recorded since the previous turn began, and a turn with
// none is typed. Each test that touches the file has a scratch folder of its own.
public sealed class WakeLedgerTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "deskbar-wakes-" + Guid.NewGuid().ToString("N"));
    DateTimeOffset clock = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    static readonly Guid Task = Guid.Parse("ec5efb52-ea38-446d-82dd-67363a962f7a");

    string FilePath => Path.Combine(folder, WakeLog.FileName);
    WakeLog Log(List<string>? traced = null) => new(FilePath, () => clock, traced is null ? null : traced.Add);

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    WakeEntry At(int minutes, WakeReason reason, string session = "s1") =>
        new(clock.AddMinutes(minutes), session, Maybe.From(Task), reason);

    // Every reason has a name, and every name reads back as its reason: the file is written in names, so a reason without
    // one would throw at the first wake and a name that does not read back would lose the line at the next start.
    [Fact]
    public void Every_reason_has_a_name_that_reads_back()
    {
        var reasons = Enum.GetValues<WakeReason>();

        Assert.All(reasons, reason => Assert.Equal(reason, WakeLedger.ReasonNamed(WakeLedger.Name(reason)).Value));
        Assert.Equal(reasons.Length, reasons.Select(WakeLedger.Name).Distinct().Count());
        Assert.Equal("limit-resume", WakeLedger.Name(WakeReason.LimitResume));
        Assert.Equal("pipe-go", WakeLedger.Name(WakeReason.PipeGo));
        Assert.True(WakeLedger.ReasonNamed(WakeLedger.Typed).HasNoValue);
    }

    [Fact]
    public void A_line_reads_back_as_the_entry_it_was_written_from()
    {
        var withTask = new WakeEntry(clock.AddMilliseconds(123), "abc-1", Maybe.From(Task), WakeReason.WatchNudge);
        var manager = new WakeEntry(clock, "mgr", Maybe<Guid>.None, WakeReason.ManagerWake);

        Assert.Equal(withTask, WakeLedger.Parse(WakeLedger.Line(withTask)).Value);
        Assert.Equal(manager, WakeLedger.Parse(WakeLedger.Line(manager)).Value);
        Assert.Equal("2026-11-29T12:00:00.0000000+00:00\tmgr\t-\tmanager-wake", WakeLedger.Line(manager));
    }

    // Task b99ae6c5: an entry that landed in a running turn carries a fifth field and reads back marked; every other line
    // keeps its four fields, so a file written before the mark reads as it did.
    [Fact]
    public void An_entry_that_landed_in_a_running_turn_keeps_its_mark()
    {
        var intoTurn = new WakeEntry(clock, "abc-1", Maybe.From(Task), WakeReason.ReserveResume, IntoTurn: true);

        Assert.Equal($"2026-11-29T12:00:00.0000000+00:00\tabc-1\t{Task:D}\treserve-resume\tinto-turn", WakeLedger.Line(intoTurn));
        Assert.Equal(intoTurn, WakeLedger.Parse(WakeLedger.Line(intoTurn)).Value);
        Assert.False(WakeLedger.Parse("2026-11-29T12:00:00.0000000+00:00\ts1\t-\tparked").Value.IntoTurn);
    }

    // A line cut short by a crash, edited by hand, or written by a later build with a reason this one does not know is
    // skipped, never fatal.
    [Theory]
    [InlineData("")]
    [InlineData("2026-11-29T12:00:00.0000000+00:00\ts1\t-")]
    [InlineData("not a time\ts1\t-\tparked")]
    [InlineData("2026-11-29T12:00:00.0000000+00:00\t\t-\tparked")]
    [InlineData("2026-11-29T12:00:00.0000000+00:00\ts1\tnot-a-guid\tparked")]
    [InlineData("2026-11-29T12:00:00.0000000+00:00\ts1\t-\tsome-later-reason")]
    [InlineData("2026-11-29T12:00:00.0000000+00:00\ts1\t-\tparked\tsome-later-mark")]
    public void A_line_that_is_not_an_entry_is_skipped(string line) =>
        Assert.True(WakeLedger.Parse(line).HasNoValue);

    [Fact]
    public void Entries_older_than_seven_days_are_not_kept()
    {
        var entries = new[] { At(-7 * 24 * 60, WakeReason.Parked), At(-7 * 24 * 60 + 1, WakeReason.SetAside) };

        Assert.Equal([WakeReason.SetAside], WakeLedger.Kept(entries, clock).Select(entry => entry.Reason));
    }

    // A resume is recorded just before the turn it causes begins, so that turn is its.
    [Fact]
    public void A_turn_takes_the_entry_recorded_just_before_it_began()
    {
        var entries = new[] { At(0, WakeReason.LimitResume) };

        var cause = WakeLedger.CauseOf(entries, "s1", clock.AddSeconds(3), Maybe.From(clock.AddMinutes(-30)));

        Assert.Equal(WakeReason.LimitResume, cause.Value.Reason);
    }

    // Nothing recorded since the previous turn began: someone typed in the session's own terminal.
    [Fact]
    public void A_turn_with_no_entry_since_the_previous_one_began_is_typed()
    {
        var entries = new[] { At(0, WakeReason.UserComment) };

        var cause = WakeLedger.CauseOf(entries, "s1", clock.AddMinutes(10), Maybe.From(clock.AddMinutes(5)));

        Assert.True(cause.HasNoValue);
        Assert.Equal(WakeLedger.Typed, WakeLedger.CauseName(cause));
    }

    // The case the spec's "until its next Stop" would lose: a comment delivered to the inbox of a busy session is recorded
    // during a turn it did not cause, and wakes the turn after the Stop. It belongs to that next turn, not the busy one.
    [Fact]
    public void A_message_left_for_a_busy_session_belongs_to_the_next_turn_not_the_busy_one()
    {
        var entries = new[] { At(0, WakeReason.WatchNudge), At(2, WakeReason.UserComment) };
        var busyTurn = clock.AddSeconds(2);
        var nextTurn = clock.AddMinutes(4);

        Assert.Equal(WakeReason.WatchNudge, WakeLedger.CauseOf(entries, "s1", busyTurn, Maybe<DateTimeOffset>.None).Value.Reason);
        Assert.Equal(WakeReason.UserComment, WakeLedger.CauseOf(entries, "s1", nextTurn, Maybe.From(busyTurn)).Value.Reason);
    }

    // Two wakes before one turn (a comment and a nudge both waiting): the last one is the turn's. Entries are written once
    // a wake went out, carrying the time it was issued, so they can be out of order in the file.
    [Fact]
    public void Of_two_entries_before_a_turn_the_later_issued_is_its_cause_whatever_order_they_were_written_in()
    {
        var entries = new[] { At(1, WakeReason.DeployCheck), At(0, WakeReason.StallAsk) };

        var cause = WakeLedger.CauseOf(entries, "s1", clock.AddMinutes(2), Maybe<DateTimeOffset>.None);

        Assert.Equal(WakeReason.DeployCheck, cause.Value.Reason);
    }

    [Fact]
    public void Another_sessions_entries_are_not_its_cause()
    {
        var entries = new[] { At(0, WakeReason.UserStart, session: "other") };

        Assert.True(WakeLedger.CauseOf(entries, "s1", clock.AddMinutes(1), Maybe<DateTimeOffset>.None).HasNoValue);
    }

    // Each call takes the cause of the turn it falls in; a call before every known turn start takes the last entry before it.
    [Fact]
    public void Attribute_gives_each_call_the_cause_of_its_turn()
    {
        var entries = new[] { At(-10, WakeReason.QueuedStart), At(0, WakeReason.LimitResume), At(20, WakeReason.ManagerComment) };
        var turns = new[] { clock.AddSeconds(5), clock.AddMinutes(10), clock.AddMinutes(21) };
        var calls = new[] { clock.AddMinutes(-5), clock.AddMinutes(1), clock.AddMinutes(11), clock.AddMinutes(22) };

        var causes = WakeLedger.Attribute(entries, "s1", turns, calls).Select(call => WakeLedger.CauseName(call.Cause));

        Assert.Equal(["queued-start", "limit-resume", WakeLedger.Typed, "manager-comment"], causes);
    }

    [Fact]
    public void The_log_keeps_its_entries_across_a_restart()
    {
        Log().Record(clock, "s1", Maybe.From(Task), WakeReason.KeeperResume);
        Log().Record(clock.AddMinutes(1), "mgr", Maybe<Guid>.None, WakeReason.ManagerWake);

        Assert.Equal([WakeReason.KeeperResume, WakeReason.ManagerWake], Log().Entries.Select(entry => entry.Reason));
        Assert.Equal(2, File.ReadAllLines(FilePath).Length);
    }

    // At start the file is rewritten without the old entries and the lines that cannot be read, so it stays a week long.
    [Fact]
    public void The_log_drops_old_entries_and_unreadable_lines_from_the_file_at_start()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllLines(FilePath,
        [
            WakeLedger.Line(At(-8 * 24 * 60, WakeReason.Parked)),
            "half a line",
            WakeLedger.Line(At(-60, WakeReason.SetAside)),
        ]);

        var log = Log();

        Assert.Equal([WakeReason.SetAside], log.Entries.Select(entry => entry.Reason));
        Assert.Equal([WakeLedger.Line(At(-60, WakeReason.SetAside))], File.ReadAllLines(FilePath));
    }

    // A Deskbar that runs for weeks prunes again about once a day, on the next wake.
    [Fact]
    public void A_long_running_log_prunes_on_the_first_wake_a_day_later()
    {
        var log = Log();
        log.Record(clock, "s1", Maybe.From(Task), WakeReason.UserStart);
        clock = clock.AddDays(8);

        log.Record(clock, "s1", Maybe.From(Task), WakeReason.UserOpen);

        Assert.Equal([WakeReason.UserOpen], log.Entries.Select(entry => entry.Reason));
        Assert.Single(File.ReadAllLines(FilePath));
    }

    [Fact]
    public void Each_entry_is_traced_with_its_reason_session_and_task()
    {
        var traced = new List<string>();

        Log(traced).Record(clock, "s1", Maybe.From(Task), WakeReason.DeployNotice);

        Assert.Contains(traced, line => line.StartsWith("wakes: deploy-notice s1 on ec5efb52-", StringComparison.Ordinal));
    }

    // Report #159: a turn a turn-end hook's feedback began, with no entry of its own, takes the cause of the turn before it
    // and is marked a follow-up; one with an entry of its own keeps it.
    [Fact]
    public void Attribute_charges_a_follow_up_turn_to_the_wake_before_it()
    {
        var entries = new[] { At(0, WakeReason.WatchNudge), At(15, WakeReason.ManagerComment) };
        var turns = new[] { clock.AddSeconds(5), clock.AddMinutes(10), clock.AddMinutes(16) };
        var calls = new[] { clock.AddMinutes(1), clock.AddMinutes(11), clock.AddMinutes(17) };

        var attributed = WakeLedger.Attribute(entries, "s1", turns, calls, new HashSet<DateTimeOffset> { clock.AddMinutes(10), clock.AddMinutes(16) });

        Assert.Equal(["watch-nudge", "watch-nudge", "manager-comment"], attributed.Select(c => WakeLedger.CauseName(c.Cause)));
        Assert.Equal([false, true, false], attributed.Select(c => c.FollowUp));
        Assert.Equal(["watch-nudge", "typed", "manager-comment"],
            WakeLedger.Attribute(entries, "s1", turns, calls).Select(c => WakeLedger.CauseName(c.Cause)));
    }
}
