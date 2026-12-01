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
    /// The hold after a check (or a trip made by hand, with no checks): a hold signal's trip starts it or adds its reason;
    /// a hold signal still tripped keeps it from running out; otherwise it stays as it was until EndsAt.
    /// </summary>
    public static Maybe<UsageHold> Next(Maybe<UsageHold> before, IReadOnlyList<UsageTrip> trips, IReadOnlyList<AlarmCheck> checks,
        DateTimeOffset now)
    {
        var live = Live(before, now);
        var holding = trips.Where(Holds).ToList();
        var stillTripped = checks.Any(check => check.Tripped && UsageAlarm.HoldSignals.Contains(check.Signal));
        return holding.Count > 0 ? Maybe.From(new UsageHold(Merged(live.Map(h => h.Trips).GetValueOrDefault([]), holding), now))
            : stillTripped ? live.Map(h => h with { LastTripped = now })
            : live;
    }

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
        + $"it lets go at {Clock(EndsAt, zone)} if nothing trips again, or now with usage-hold off";

    /// <summary>The trace's line when a hold starts or takes another signal.</summary>
    public static string TraceStarted(UsageHold hold) =>
        $"usage hold: on for {string.Join(", ", hold.Trips.Select(trip => trip.Signal))}, until {hold.EndsAt.ToString("HH:mm:ss'Z'", CultureInfo.InvariantCulture)} unless renewed";

    /// <summary>The trace's line when a hold ends, by itself or let go.</summary>
    public static string TraceEnded(UsageHold hold, string how) =>
        $"usage hold: off ({how}); it held for {string.Join(", ", hold.Trips.Select(trip => trip.Signal))}";

    static string Clock(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
}
