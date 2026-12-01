using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE HOLD (section 3 of docs/superpowers/specs/2026-11-29-usage-watch-design.md, Deskbar task ec5efb52, the last part of
// the usage watch's step 1). When reload storm or early limit trips (UsageAlarm.HoldSignals), Deskbar stops
// starting its own automatic work at once: the pace of the usage pacing design (UsagePace, pacing step 3) goes to 0
// through its seam, ClaudeSessions.PaceHold, with this hold's reason in words. Every gate the pace feeds (the keeper's
// resumes, queued starts, wrap_up and held wakes, CommentWaker's deliveries, the stalled ask, the manager's event wakes,
// `task go` from the pipe) then waits. Petre's own roads (user-comment, user-start, his clicks, his messages to the
// manager) never go through the pace, so they are not held. Nothing that runs is stopped: a turn cut short wastes the
// context it already paid for.
//
// Runaway, empty wakes and spent elsewhere do not hold: the first two are about particular sessions, and the third is not
// this machine's doing, so a hold for everything would only punish the rest (section 3). Fast burn does not hold either
// since Deskbar task 37051396: a burn is usually real work, holding it only delays the same spend, and the pace already
// answers spending (UsageAlarm.HoldSignals says more).
//
// HOW IT ENDS, whichever comes first:
//   * Petre lets go: `deskbar.cmd usage-hold off`, which the investigator also runs when he picks that option.
//   * By itself, QuietFor after a hold signal was last seen tripped. Each 30-second check that still finds one tripped
//     moves LastTripped up, so the hold lasts as long as the burst plus half an hour. When the checks stop because nothing
//     runs, LastTripped stays where it was and the hold still ends on time: with nothing running, nothing on this machine
//     is spending.
//   * EARLY LIMIT, AS SOON AS A FRESH READING SAYS THE LIMIT IS BACK (Deskbar task baf83d68, Petre, 2026-12-01: "holding
//     should reevaluate based on limit changes. i am changing claude accounts or resetting manually"). Measured that day
//     in the trace: the hold held for early-limit from 15:37 (the five-hour window at 98% with two hours to its reset);
//     at 16:00:12 he switched accounts and the next reading said 0%, the early-limit check fell to 0 at 16:00:25, and the
//     hold still sat until 16:30:05, half an hour after its last trip. The five sessions the reserve stop had stopped
//     waited behind it the whole time, since the pace is 0 while the hold stands. The half hour is right for a burst of
//     reloads, which comes and goes between checks, but early limit is a reading, and a reading taken after its trip that
//     shows the window well under the line (LiftMargin points below it, so 95% then 94% does not hold, let go, hold) is
//     the account saying the limit is back: an account switch, a reset by hand, a window that reset. Its trip leaves
//     the hold then (LimitsBack), and the hold ends at once if it was the only reason. A reload storm in the same hold
//     keeps its own half hour (its LastTripped may still carry early limit's last check, so it can hold a little longer
//     than its own trip alone would; both at once is rare, and over-holding is the safe side).
// A signal that stays tripped after Petre lets go does not hold again: a trip is a signal going from not tripped to
// tripped (UsageAlarm.Step), so only a fresh burst holds again.
//
// Held work is not lost: the keeper's queue, deploy checks and watch nudges come round again once the pace lets them, as
// they do under the pace's own limit.
//
// In memory only. After a restart nothing is tripped, so a burst still going trips again on the first sum and holds again.
//
// PURE: the hold before, the check's trips and checks, and "now" in; the hold after out.

/// <summary>
/// A hold in force: the trips of the hold signals that started or renewed it (the latest of each signal, first-tripped
/// signal first) and when a hold signal was last seen tripped.
/// </summary>
public sealed record UsageHold(IReadOnlyList<UsageTrip> Trips, DateTimeOffset LastTripped)
{
    /// <summary>The hold ends by itself this long after no hold signal is tripped any more (the design's 30 minutes).</summary>
    public static readonly TimeSpan QuietFor = TimeSpan.FromMinutes(30);

    /// <summary>When the hold ends by itself unless a hold signal is seen tripped again before then.</summary>
    public DateTimeOffset EndsAt => LastTripped + QuietFor;

    /// <summary>Whether a trip's signal is one the hold holds on (reload storm, early limit).</summary>
    public static bool Holds(UsageTrip trip) =>
        UsageAlarm.Named(trip.Signal).Map(UsageAlarm.HoldSignals.Contains).GetValueOrDefault(false);

    /// <summary>The hold if it is still in force at <paramref name="now"/>: none once it has run out.</summary>
    public static Maybe<UsageHold> Live(Maybe<UsageHold> hold, DateTimeOffset now) => hold.Where(h => now < h.EndsAt);

    /// <summary>
    /// How far under its threshold early limit's reading must be before its trip leaves the hold (see EARLY LIMIT in the
    /// header): a reading that wavers a point around the line does not hold, let go and hold again.
    /// </summary>
    public const double LiftMargin = 5;

    /// <summary>
    /// The hold after a check (or a trip made by hand, with no checks): a hold signal's trip starts it or adds its reason;
    /// a hold signal still tripped keeps it from running out; early limit's trip leaves it once a reading taken after the
    /// trip shows the limit back (LimitsBack), and the hold ends if nothing else holds; otherwise it stays as it was until
    /// EndsAt.
    /// </summary>
    /// <param name="readAt">
    /// When the latest reading the checks looked at was taken (the window's latest, AlarmInput.Readings), none when the
    /// caller has none (a trip made by hand): early limit's trip leaves the hold only on a reading newer than the trip.
    /// </param>
    public static Maybe<UsageHold> Next(Maybe<UsageHold> before, IReadOnlyList<UsageTrip> trips, IReadOnlyList<AlarmCheck> checks,
        DateTimeOffset now, Maybe<DateTimeOffset> readAt = default)
    {
        var live = LimitsBack(Live(before, now), checks, readAt);
        var holding = trips.Where(Holds).ToList();
        var stillTripped = checks.Any(check => check.Tripped && UsageAlarm.HoldSignals.Contains(check.Signal));
        return holding.Count > 0 ? Maybe.From(new UsageHold(Merged(live.Map(h => h.Trips).GetValueOrDefault([]), holding), now))
            : stillTripped ? live.Map(h => h with { LastTripped = now })
            : live;
    }

    /// <summary>
    /// The hold with early limit's trip taken out when the account says the limit is back (EARLY LIMIT in the header):
    /// early limit's check is off, or LiftMargin points or more under its threshold, on a reading taken after that trip.
    /// None when early limit was the hold's only reason. Any other hold is returned as it came.
    /// </summary>
    public static Maybe<UsageHold> LimitsBack(Maybe<UsageHold> hold, IReadOnlyList<AlarmCheck> checks, Maybe<DateTimeOffset> readAt)
    {
        var early = UsageAlarm.Name(UsageSignal.EarlyLimit);
        var back = checks.Any(check => check.Signal == UsageSignal.EarlyLimit
            && (check.Threshold is not { } threshold || check.Value <= threshold - LiftMargin));
        return hold.Bind(h => h.Trips.TryFirst(trip => trip.Signal == early)
            .Where(trip => back && readAt.Map(at => at > trip.At).GetValueOrDefault(false))
            .Match(
                _ => h.Trips.Where(trip => trip.Signal != early).ToList() is { Count: > 0 } rest
                    ? Maybe.From(h with { Trips = rest })
                    : Maybe<UsageHold>.None,
                () => Maybe.From(h)));
    }

    /// <summary>Whether the hold holds for early limit, which a fresh reading can lift before EndsAt (LimitsBack).</summary>
    public bool ForEarlyLimit => Trips.Any(trip => trip.Signal == UsageAlarm.Name(UsageSignal.EarlyLimit));

    // One trip a signal, the latest, in the order the signals first held.
    static IReadOnlyList<UsageTrip> Merged(IReadOnlyList<UsageTrip> before, IReadOnlyList<UsageTrip> added) =>
        before.Concat(added).GroupBy(trip => trip.Signal).Select(group => group.Last()).ToList();

    // --- words ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The hold's reason, which the pace takes as its "why": in `deskbar.cmd usage`, the bar's tooltip and the trace.
    /// "the usage alarm holds Deskbar's own work (reload-storm at 10:04: 6 cold reloads of 100K tokens or more in 10
    /// minutes); it lets go at 10:41 if nothing trips again, or now with usage-hold off".
    /// </summary>
    public string Reason(TimeZoneInfo zone) =>
        $"the usage alarm holds Deskbar's own work ({string.Join("; ", Trips.Select(trip => $"{trip.Signal} at {Clock(trip.At, zone)}: {trip.Summary}"))}); "
        + $"it lets go at {Clock(EndsAt, zone)} if nothing trips again"
        // Early limit lets go sooner, on the first reading that shows the limit back (LimitsBack).
        + (ForEarlyLimit ? ", sooner once a reading shows the limit back" : "")
        + ", or now with usage-hold off";

    /// <summary>The trace's line when a hold starts or takes another signal.</summary>
    public static string TraceStarted(UsageHold hold) =>
        $"usage hold: on for {string.Join(", ", hold.Trips.Select(trip => trip.Signal))}, until {hold.EndsAt.ToString("HH:mm:ss'Z'", CultureInfo.InvariantCulture)} unless renewed";

    /// <summary>How a hold ended, or narrowed, when a fresh reading showed the limit back (LimitsBack), for the trace and the log.</summary>
    public const string LimitsBackHow = "a fresh reading shows the usage limit back";

    /// <summary>The trace's line when a hold ends, by itself or let go.</summary>
    public static string TraceEnded(UsageHold hold, string how) =>
        $"usage hold: off ({how}); it held for {string.Join(", ", hold.Trips.Select(trip => trip.Signal))}";

    static string Clock(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
}
