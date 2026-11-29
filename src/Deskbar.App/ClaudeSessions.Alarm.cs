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
// The hold (section 3) comes after the usage pacing design's step 3; it will read AlarmChecks for its signals
// (UsageAlarm.HoldSignals).
public sealed partial class ClaudeSessions
{
    /// <summary>How often the alarm's values go to the trace while nothing changes.</summary>
    public static readonly TimeSpan AlarmTraceEvery = TimeSpan.FromMinutes(5);

    readonly Subject<UsageTrip> alarmTrips = new();
    IReadOnlySet<UsageSignal> alarmTripped = ImmutableHashSet<UsageSignal>.Empty;
    Maybe<DateTimeOffset> alarmTraced = Maybe<DateTimeOffset>.None;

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
        var calls = turns.SelectMany(session => Attributed(session.Key, session.Value, entries, since)).ToList();
        // The window's readings since the last window change; right after a start, before the meter has read again, the
        // stored reading stands in, so early limit still has something to look at.
        var readings = windowReadings.IsEmpty && manager.State.Usage?.FiveHour is { } stored ? [stored] : windowReadings.ToArray();
        var checks = UsageAlarm.Check(new AlarmInput(now, rate, ledger, calls, readings), manager.State.UsageAlarm);
        var (trips, tripped) = UsageAlarm.Step(alarmTripped, checks, now);
        var changed = !tripped.SetEquals(alarmTripped);
        AlarmChecks = checks;
        alarmTripped = tripped;
        if (changed || alarmTraced.Match(at => now - at >= AlarmTraceEvery, () => true))
        {
            trace?.Invoke(UsageAlarm.TraceLine(checks, trips));
            alarmTraced = now;
        }
        trips.ToList().ForEach(alarmTrips.OnNext);
    }

    // A session's calls since the alarm's look-back, each with the wake that started its turn, as the digest ties them
    // (UsageDigest.CallsOf does the same from lines read whole).
    static IEnumerable<DigestCall> Attributed(string sessionId, SessionTurns session, IReadOnlyList<WakeEntry> entries, DateTimeOffset since)
    {
        var calls = session.Calls.Where(call => call.At >= since).OrderBy(call => call.At).ToList();
        var causes = WakeLedger.Attribute(entries, sessionId, session.TurnStarts, calls.Select(call => call.At));
        return calls.Zip(causes, (call, cause) =>
            new DigestCall(sessionId, call, WakeLedger.CauseName(cause.Cause), cause.Cause.Map(entry => entry.At)));
    }

    /// <summary>A session's calls in the sum (its subagents' included) and when each of its turns began.</summary>
    sealed record SessionTurns(IReadOnlyList<UsageCall> Calls, IReadOnlyList<DateTimeOffset> TurnStarts);
}
