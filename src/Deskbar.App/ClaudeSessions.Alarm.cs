using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE USAGE ALARM, RUN (step 1 of docs/superpowers/specs/2026-11-29-usage-watch-design.md, section 2; the six signals and
// their arithmetic are Core's UsageAlarm). This half runs them:
//
//   * On every sum of the dead reckoning (ClaudeSessions.Reckoning.cs, every 30 seconds while sessions run), right after
//     the estimate, on the UI thread. No reading, probe or model call of its own: the sum's ledger, the rate it reckoned
//     at, the window's readings, and each session's calls and turn starts, which the sum's reader keeps as the files grow
//     (UsageReader.TurnStartsOf). Each call is tied to the wake that started its turn with the wake ledger's own
//     attribution (WakeLedger.Attribute over WakeLog's entries), the same the investigator's digest uses.
//   * Which signals are tripped is kept in memory. A signal going from not tripped to tripped is a trip (UsageAlarm.Step),
//     pushed on AlarmTrips; the App hands each one to the usage investigator (UsageInvestigationActions.Trip), which owns
//     the cooldown and the day's cap. A signal that stays tripped trips once; it can trip again after it clears. After a
//     restart nothing is tripped, so a burst still going trips again, and the investigator's cooldown turns that into a
//     line on the open investigation.
//   * The trace (when trace.on) gets a line with every signal's value whenever the tripped set changes, and every
//     AlarmTraceEvery while sessions run, so the first weeks' numbers can be read back to move the thresholds.
//
//
// THE HOLD (section 3; when it starts and ends is Core's UsageHold). Each check hands its trips and checks to UsageHold.Next
// right after Step: a trip of reload storm or early limit (not fast burn, UsageAlarm.HoldSignals says why) starts or
// widens the hold, a hold signal still
// tripped keeps it going. The pace reads it through PaceHold (the App sets PaceHold = HoldReason), so while it is in force
// the pace is 0 and only Petre's own roads start work. It ends 30 minutes after no hold signal is tripped, checked
// whenever anything asks (the pace asks on every gate, the bar on every redraw), so it needs no timer of its own, or at
// once with `usage-hold off` (ReleaseHold). A trip made by hand with `usage-alarm test` holds too (HoldFor), so the hold
// can be tried without a real burst. The trace gets a line when it starts, widens and ends. Early limit lets go sooner:
// its trip leaves the hold on the first reading after it that shows the limit back (UsageHold.LimitsBack, task baf83d68,
// after an account switch at 16:00 on 2026-12-01 left the hold standing until 16:30), so each check hands Next the
// latest reading's time.
public sealed partial class ClaudeSessions
{
    /// <summary>How often the alarm's values go to the trace while nothing changes.</summary>
    public static readonly TimeSpan AlarmTraceEvery = TimeSpan.FromMinutes(5);

    readonly Subject<UsageTrip> alarmTrips = new();
    IReadOnlySet<UsageSignal> alarmTripped = ImmutableHashSet<UsageSignal>.Empty;
    Maybe<DateTimeOffset> alarmTraced = Maybe<DateTimeOffset>.None;
    Maybe<UsageHold> hold = Maybe<UsageHold>.None;

    /// <summary>
    /// The wake ledger's entries (WakeLog.Entries in the app), read on each check to tie calls to wakes. Set once by the
    /// App after the wake log is built; until then no call has a wake, and empty wakes reads 0.
    /// </summary>
    public Func<IReadOnlyList<WakeEntry>> WakeEntries { get; set; } = () => [];

    /// <summary>The latest check of every signal (UsageAlarm.Check), empty before the first sum. Read on the UI thread.</summary>
    public IReadOnlyList<AlarmCheck> AlarmChecks { get; private set; } = [];

    /// <summary>Each signal as it trips, on the UI thread. The App hands them to the usage investigator.</summary>
    public IObservable<UsageTrip> AlarmTrips => alarmTrips.AsObservable();

    // After a sum: the signals at the sum's moment, their trips, and the trace line when due.
    void CheckAlarm(DateTimeOffset now, UsageLedger ledger, IReadOnlyDictionary<string, SessionTurns> turns, ReckoningRate rate)
    {
        var entries = WakeEntries();
        var since = now - UsageAlarm.LookBack;
        // The oldest transcript first, so a call a fork copied counts for the session that made it (UsageDigest.Once).
        var calls = UsageDigest.Once(turns.OrderBy(session => session.Value.Created)
            .SelectMany(session => Attributed(session.Key, session.Value, entries, since)));
        // The window's readings since the last window change; right after a start, before the meter has read again, the
        // stored reading stands in, so early limit still has something to look at.
        var readings = windowReadings.IsEmpty && manager.State.Usage?.FiveHour is { } stored ? [stored] : windowReadings.ToArray();
        // The calls whose big write is expected work (a subagent's, the first after a compaction), which reload storm
        // leaves out (task 55a27e9a).
        var rewrites = turns.Values.SelectMany(session => session.Rewrites).ToHashSet(StringComparer.Ordinal);
        var checks = UsageAlarm.Check(new AlarmInput(now, rate, ledger, calls, readings, rewrites), manager.State.UsageAlarm);
        var (trips, tripped) = UsageAlarm.Step(alarmTripped, checks, now);
        var changed = !tripped.SetEquals(alarmTripped);
        AlarmChecks = checks;
        alarmTripped = tripped;
        if (changed || alarmTraced.Match(at => now - at >= AlarmTraceEvery, () => true))
        {
            trace?.Invoke(UsageAlarm.TraceLine(checks, trips));
            alarmTraced = now;
        }
        // The usage log (task 3206e543): each trip, before the hold it may start.
        trips.ToList().ForEach(trip => Log(UsageEventKind.Alarm, Maybe<Guid>.None, UsageEvents.Trip(trip)));
        // The latest reading's time lets early limit's trip leave the hold once a reading after it shows the limit back
        // (UsageHold.LimitsBack, task baf83d68: an account switch or a reset by hand).
        Hold(trips, checks, now, readings.Select(reading => reading.ReadAt).OrderBy(at => at).TryLast());
        trips.ToList().ForEach(alarmTrips.OnNext);
    }

    /// <summary>
    /// The hold's reason while it is in force (UsageHold.Reason), none otherwise: what PaceHold hands the pace. Read on the
    /// UI thread.
    /// </summary>
    public Maybe<string> HoldReason() => LiveHold(scheduler.Now).Map(h => h.Reason(TimeZoneInfo.Local));

    /// <summary>
    /// A trip made by hand (`usage-alarm test <signal>`) holds as a real one does when its signal is a hold signal, so
    /// the hold can be tried without a real burst; any other signal leaves the hold as it is. Says what it did.
    /// </summary>
    public string HoldFor(UsageTrip trip)
    {
        Hold([trip], [], scheduler.Now);
        return UsageHold.Holds(trip) ? $"Deskbar's own work is held until {hold.Value.EndsAt.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)}, or until usage-hold off" : "";
    }

    /// <summary>
    /// `usage-hold off`: the hold ends now, whatever is still tripped. A signal that stays tripped does not hold again;
    /// only a fresh trip does. Refused when nothing is held.
    /// </summary>
    public Result<string> ReleaseHold() =>
        LiveHold(scheduler.Now)
            .ToResult("Nothing is held: Deskbar's own work goes by the usage pace.")
            .Tap(was =>
            {
                hold = Maybe<UsageHold>.None;
                trace?.Invoke(UsageHold.TraceEnded(was, "let go with usage-hold off"));
                Log(UsageEventKind.Hold, Maybe<Guid>.None, UsageEvents.HoldEnded(was, "let go with usage-hold off", scheduler.Now, TimeZoneInfo.Local));
            })
            .Map(was => $"Let go: Deskbar's own work goes by the usage pace again (it held for {string.Join(", ", was.Trips.Select(trip => trip.Signal))}).");

    // The hold after this check, with a trace line when it starts or takes another signal.
    void Hold(IReadOnlyList<UsageTrip> trips, IReadOnlyList<AlarmCheck> checks, DateTimeOffset now, Maybe<DateTimeOffset> readAt = default)
    {
        var before = LiveHold(now);
        hold = UsageHold.Next(before, trips, checks, now, readAt);
        // THE LIMIT BACK (task baf83d68): a fresh reading lifted early limit's trip (UsageHold.LimitsBack). When that was the
        // hold's only reason the hold ends here, said as LiveHold says a hold that ran out; when a reload storm still holds,
        // the trace says it narrowed. The pace reads the hold on its next gate, so the reserve stop's carry-ons and the
        // waiting starts go at the next poll instead of half an hour later.
        if (before.HasValue && hold.HasNoValue)
        {
            trace?.Invoke(UsageHold.TraceEnded(before.Value, UsageHold.LimitsBackHow));
            Log(UsageEventKind.Hold, Maybe<Guid>.None, UsageEvents.HoldEnded(before.Value, UsageHold.LimitsBackHow, now, TimeZoneInfo.Local));
        }
        else if (before.Map(was => was.ForEarlyLimit).GetValueOrDefault(false) && hold.Map(h => !h.ForEarlyLimit).GetValueOrDefault(false))
            trace?.Invoke($"usage hold: early-limit let go ({UsageHold.LimitsBackHow}); it still holds for {string.Join(", ", hold.Value.Trips.Select(t => t.Signal))}");
        // A new signal (not a fresh trip of one it already holds for) is a start in the log; the trace keeps its old rule.
        // A signal that left (early limit lifted above) is not a start: only a signal the hold did not have before is.
        var startsOrWidens = hold.HasValue && before.Map(was => !hold.Value.Trips.Select(t => t.Signal).ToHashSet().IsSubsetOf(was.Trips.Select(t => t.Signal))).GetValueOrDefault(true);
        // Only a trip changes the trips in a way worth a start line; early limit leaving was said above.
        if (hold.HasValue && trips.Any(UsageHold.Holds) && before.Map(was => !was.Trips.SequenceEqual(hold.Value.Trips)).GetValueOrDefault(true))
            trace?.Invoke(UsageHold.TraceStarted(hold.Value));
        // THE USAGE LOG (task 3206e543): the start, and every move of the end by HoldMoveLogged or more. On 2026-11-30 the
        // end moved on each 30-second check while fast burn stayed tripped, from 20:22 to 20:36, and nothing said so; a
        // line every check would bury the rest, so it is said once each five minutes it moved.
        if (startsOrWidens)
        {
            Log(UsageEventKind.Hold, Maybe<Guid>.None, UsageEvents.HoldStarted(before, hold.Value, TimeZoneInfo.Local));
            holdLoggedEnd = hold.Value.EndsAt;
        }
        else if (hold.HasValue && UsageEvents.HoldMoved(holdLoggedEnd, hold.Value, now))
        {
            Log(UsageEventKind.Hold, Maybe<Guid>.None, UsageEvents.HoldMovedTo(hold.Value, TimeZoneInfo.Local));
            holdLoggedEnd = hold.Value.EndsAt;
        }
    }

    // The hold's end as the usage log last said it, so its moves are said at most once each HoldMoveLogged.
    DateTimeOffset holdLoggedEnd;

    // The hold if it is still in force; one that has run out is dropped here, with its trace line.
    Maybe<UsageHold> LiveHold(DateTimeOffset now)
    {
        var live = UsageHold.Live(hold, now);
        if (hold.HasValue && live.HasNoValue)
        {
            trace?.Invoke(UsageHold.TraceEnded(hold.Value, $"no hold signal tripped for {UsageHold.QuietFor.TotalMinutes:0} minutes"));
            Log(UsageEventKind.Hold, Maybe<Guid>.None,
                UsageEvents.HoldEnded(hold.Value, $"no hold signal tripped for {UsageHold.QuietFor.TotalMinutes:0} minutes", now, TimeZoneInfo.Local));
        }
        hold = live;
        return live;
    }

    // A session's calls since the alarm's look-back, each with the wake that started its turn, as the digest ties them
    // (UsageDigest.CallsOf does the same from lines read whole).
    static IEnumerable<DigestCall> Attributed(string sessionId, SessionTurns session, IReadOnlyList<WakeEntry> entries, DateTimeOffset since)
    {
        var calls = session.Calls.Where(call => call.At >= since).OrderBy(call => call.At).ToList();
        var causes = WakeLedger.Attribute(entries, sessionId, session.TurnStarts, calls.Select(call => call.At), session.FollowUps);
        return calls.Zip(causes, (call, cause) =>
            new DigestCall(sessionId, call, WakeLedger.CauseName(cause.Cause), cause.Cause.Map(entry => entry.At), cause.FollowUp));
    }

    /// <summary>
    /// A session's calls in the sum (its subagents' included), when each of its turns began, and the keys of its calls
    /// that are expected rewrites rather than cold reloads (UsageReader.RewritesOf), and the turn starts a turn-end hook's
    /// feedback began (UsageReader.FollowUpsOf), which attribution charges to the wake before them;
    /// Created is when its oldest transcript was made.
    /// </summary>
    sealed record SessionTurns(IReadOnlyList<UsageCall> Calls, IReadOnlyList<DateTimeOffset> TurnStarts, IReadOnlySet<string> Rewrites,
        IReadOnlySet<DateTimeOffset> FollowUps, DateTimeOffset Created);
}
