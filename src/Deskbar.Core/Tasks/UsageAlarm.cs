using System.Collections.Immutable;
using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE USAGE ALARM (section 2 of docs/superpowers/specs/2026-11-29-usage-watch-design.md, Deskbar task ec5efb52, step 1 of
// the usage watch). On the morning of 2026-11-29, 62% of a fresh five-hour window went in 18 minutes across 33 sessions
// and nobody knew until Petre saw the number. The pace of the usage pacing design keeps Deskbar's own wakes from burning
// the window too fast, but it does not see a runaway session that is already running, Petre's own bursts, use on
// claude.ai or another machine, or a wake road that fires when it should not. These six signals watch for those.
//
// Computed every 30 seconds, on the same sum the dead reckoning makes (UsageReckoning, pacing step 2): no reading, probe or
// model call of its own. Every amount is points of the five-hour window, converted with the reckoning's rate k (dollars
// without cache reads a point, see UsageReckoning's header for why that unit), never below the default rate
// (UsageReckoning.Counting). A trip carries that rate, and its digest and audit count at it (report #201).
//
//   signal           trips when (the default, each a setting: `usage-alarm <signal> <value>|off`)
//   fast-burn        15 points or more in the last 15 minutes, this machine's transcripts
//   reload-storm     5 or more calls in 10 minutes that each wrote 100K tokens or more to the cache (cold reloads)
//                    in turns Deskbar woke; reloads in turns Petre started are named but not counted (task 45dfd9b3),
//                    and so are a subagent's writes and the first write after a compaction (task 55a27e9a)
//   runaway          one session spends 6 points or more in 15 minutes, its subagents' calls included; a single cold
//                    reload in a turn the user started is named but not counted (report #188)
//   empty-wakes      3 or more of Deskbar's own wakes issued in the last 30 minutes ended within 7 calls at a point or
//                    more each (the digest's rule, UsageDigest.IsEmpty, so both count the same wakes, report #159)
//   early-limit      a refused reading, or one of 95% or more, with more than 90 minutes left to the reset
//   spent-elsewhere  between the window's two latest readings, it rose 10 points or more beyond what this machine's
//                    transcripts explain (claude.ai and other computers spend from the same window)
//
// The numbers are first guesses from the one morning measured; the first weeks run with the trace on so they can be moved.
// A TRIP is a signal going from not tripped to tripped (Step): a signal that stays tripped across sums is one trip, and it
// can trip again once it has cleared. A trip is a UsageTrip, the usage investigator's own record (UsageDigest.cs, step 2
// of the watch), handed to it as it is. The hold (section 3) is built after the pacing design's step 3; HoldSignals names
// the signals it will hold on.
//
// PURE: calls, readings, settings and "now" in, checks and trips out. ClaudeSessions (ClaudeSessions.Alarm.cs) runs it on
// each sum and keeps which signals are tripped.

/// <summary>The six signals, in the design's order.</summary>
public enum UsageSignal
{
    FastBurn,
    ReloadStorm,
    Runaway,
    EmptyWakes,
    EarlyLimit,
    SpentElsewhere,
}

/// <summary>Everything one check reads.</summary>
/// <param name="At">The moment checked (the sum's).</param>
/// <param name="Rate">The reckoning's rate, dollars without cache reads a point.</param>
/// <param name="Ledger">Every call this machine made over the reckoning's look-back, subagents' included.</param>
/// <param name="Calls">The same calls, each with its session and the wake that started its turn
/// (UsageDigest.CallsOf), reaching back at least <see cref="UsageAlarm.LookBack"/>.</param>
/// <param name="Readings">The five-hour window's readings, of the latest reading's window, in any order.</param>
/// <param name="Rewrites">The keys (UsageCall.Key) of calls whose big cache write is expected work, not a cold reload: every
/// call of a subagent and the first call after a compaction (UsageReader.RewritesOf). None given: every call counts.</param>
public sealed record AlarmInput(
    DateTimeOffset At, ReckoningRate Rate, UsageLedger Ledger, IReadOnlyList<DigestCall> Calls, IReadOnlyList<UsageWindow> Readings,
    IReadOnlySet<string>? Rewrites = null);

/// <summary>
/// One signal at one moment: what it measured, what it trips at (none: off), and both in words. <paramref name="Rate"/> is
/// the rate its points were counted at, which its trip hands to the digest and the audit.
/// </summary>
public sealed record AlarmCheck(UsageSignal Signal, double Value, double? Threshold, string Summary, ReckoningRate? Rate = null)
{
    /// <summary>The signal is on and its value reached the threshold.</summary>
    public bool Tripped => Threshold is { } threshold && Value >= threshold - 1e-9;
}

public static class UsageAlarm
{
    /// <summary>The window fast burn and runaway measure.</summary>
    public static readonly TimeSpan BurnSpan = TimeSpan.FromMinutes(15);

    /// <summary>A session's cold reload is a resume after this long without a call: the shorter of the two cache lifetimes.</summary>
    public static readonly TimeSpan ResumeIdle = TimeSpan.FromMinutes(5);

    /// <summary>The window reload storm counts in.</summary>
    public static readonly TimeSpan ReloadSpan = TimeSpan.FromMinutes(10);

    /// <summary>The window empty wakes counts in: wakes issued this recently.</summary>
    public static readonly TimeSpan EmptySpan = TimeSpan.FromMinutes(30);

    /// <summary>How far back the attributed calls must reach (the longest of the spans).</summary>
    public static readonly TimeSpan LookBack = EmptySpan;

    /// <summary>Early limit counts only while the reset is further away than this.</summary>
    public static readonly TimeSpan EarlyBy = TimeSpan.FromMinutes(90);

    /// <summary>An empty wake still cost at least this many points (the design's "1 point or more each").</summary>
    public const double EmptyWakePoints = 1;

    /// <summary>
    /// The signals the hold (section 3, built after pacing step 3) holds Deskbar's automatic roads on: the two that say
    /// something is wrong, not merely busy. Reload storm is waste (cold contexts written again), early limit means the
    /// window is nearly gone long before its reset.
    /// </summary>
    // Fast burn is NOT here (Deskbar task 37051396, Petre, 2026-12-01: "i don't see a good reason to hold a task simply
    // because of the burn", "this would still consume the limit after 13:55"). A fast burn is usually a lot of real work,
    // and holding it only moves the same work half an hour later: the held start spends the same points once the hold
    // lets go. The pace already answers spending, from the points left (UsagePace), and the investigator still gets every
    // fast-burn trip, so a burn that is a bug is still looked at; it just no longer stops Deskbar's own starts on its own.
    // Measured that day: after an account switch the hold sat at 13:55 while the pace alone allowed one session with three
    // running, so the hold changed nothing a start could see.
    public static readonly IReadOnlySet<UsageSignal> HoldSignals =
        ImmutableHashSet.Create(UsageSignal.ReloadStorm, UsageSignal.EarlyLimit);

    /// <summary>The design's first guesses (section 2's table).</summary>
    public static readonly IReadOnlyDictionary<UsageSignal, double> Defaults = new Dictionary<UsageSignal, double>
    {
        [UsageSignal.FastBurn] = 15,
        [UsageSignal.ReloadStorm] = 5,
        [UsageSignal.Runaway] = 6,
        [UsageSignal.EmptyWakes] = 3,
        [UsageSignal.EarlyLimit] = 95,
        [UsageSignal.SpentElsewhere] = 10,
    }.ToImmutableDictionary();

    static readonly ImmutableDictionary<UsageSignal, string> Names = new Dictionary<UsageSignal, string>
    {
        [UsageSignal.FastBurn] = "fast-burn",
        [UsageSignal.ReloadStorm] = "reload-storm",
        [UsageSignal.Runaway] = "runaway",
        [UsageSignal.EmptyWakes] = "empty-wakes",
        [UsageSignal.EarlyLimit] = "early-limit",
        [UsageSignal.SpentElsewhere] = "spent-elsewhere",
    }.ToImmutableDictionary();

    /// <summary>Every signal, in the design's order.</summary>
    public static IReadOnlyList<UsageSignal> All { get; } = Enum.GetValues<UsageSignal>();

    /// <summary>The signal's name on the pipe, in the trace and in a trip ("fast-burn").</summary>
    public static string Name(UsageSignal signal) => Names[signal];

    /// <summary>Whether a trip's figure is spending counted in points; the others count reloads or show the meter's reading.</summary>
    public static bool InPoints(string signal) =>
        Named(signal).Map(s => s is not (UsageSignal.ReloadStorm or UsageSignal.EarlyLimit)).GetValueOrDefault(false);

    /// <summary>The signal a pipe name stands for; none for anything else.</summary>
    public static Maybe<UsageSignal> Named(string name) =>
        Names.TryFirst(pair => string.Equals(pair.Value, name.Trim(), StringComparison.OrdinalIgnoreCase)).Map(pair => pair.Key);

    // --- settings ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The threshold in force for a signal, from the settings Petre made (AppState.UsageAlarm, by signal name): a signal
    /// not named there has its default, one named with no value is off.
    /// </summary>
    public static double? Threshold(IReadOnlyDictionary<string, double?>? settings, UsageSignal signal) =>
        settings is not null && settings.TryGetValue(Name(signal), out var set) ? set : Defaults[signal];

    /// <summary>
    /// The settings after `usage-alarm <signal> <value>|off|default`: a positive number (early-limit at most 100) sets it,
    /// off turns the signal off, default forgets the setting.
    /// </summary>
    public static Result<IReadOnlyDictionary<string, double?>> Set(IReadOnlyDictionary<string, double?>? settings, string signal, string value)
    {
        var current = (settings ?? ImmutableDictionary<string, double?>.Empty).ToImmutableDictionary();
        return Named(signal)
            .ToResult($"'{signal}' is not a usage alarm signal; the signals are {string.Join(", ", All.Select(Name))}")
            .Bind(found => value.Trim().ToLowerInvariant() switch
            {
                "off" => Result.Success<IReadOnlyDictionary<string, double?>>(current.SetItem(Name(found), null)),
                "default" => Result.Success<IReadOnlyDictionary<string, double?>>(current.Remove(Name(found))),
                var text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    && number > 0 && (found != UsageSignal.EarlyLimit || number <= 100) =>
                    Result.Success<IReadOnlyDictionary<string, double?>>(current.SetItem(Name(found), number)),
                _ => Result.Failure<IReadOnlyDictionary<string, double?>>(
                    $"'{value}' is not a value for {Name(found)}: a number above 0{(found == UsageSignal.EarlyLimit ? " and at most 100" : "")}, off or default"),
            });
    }

    // --- the check -----------------------------------------------------------------------------------------------------

    /// <summary>Every signal at <see cref="AlarmInput.At"/>, in the design's order, with the thresholds in force.</summary>
    /// <remarks>Counted at UsageReckoning.Counting of the input's rate, which every check carries on to its trip.</remarks>
    public static IReadOnlyList<AlarmCheck> Check(AlarmInput input, IReadOnlyDictionary<string, double?>? settings)
    {
        var counted = input with { Rate = UsageReckoning.Counting(input.Rate) };
        return All.Select(signal => Measure(counted, signal, Threshold(settings, signal)) with { Rate = counted.Rate }).ToList();
    }

    static AlarmCheck Measure(AlarmInput input, UsageSignal signal, double? threshold) =>
        signal switch
        {
            UsageSignal.FastBurn => FastBurn(input, threshold),
            UsageSignal.ReloadStorm => ReloadStorm(input, threshold),
            UsageSignal.Runaway => Runaway(input, threshold),
            UsageSignal.EmptyWakes => EmptyWakes(input, threshold),
            UsageSignal.EarlyLimit => EarlyLimit(input, threshold),
            _ => SpentElsewhere(input, threshold),
        };

    // Points this machine spent in the last 15 minutes.
    static AlarmCheck FastBurn(AlarmInput input, double? threshold)
    {
        var points = UsageReckoning.PointsOf(input.Ledger.Units(input.At - BurnSpan, input.At), input.Rate);
        return new(UsageSignal.FastBurn, points, threshold, Inv($"{points:0.0} points in 15 minutes{Priced(input.Rate)}"));
    }

    // Calls in the last 10 minutes that wrote a whole conversation to the cache (the digest's ReloadTokens), counting only
    // those in turns Deskbar itself woke.
    //
    // ONLY DESKBAR'S OWN (Deskbar task 45dfd9b3, Petre picked it on 2026-12-12). Reload storm holds, and the hold stops
    // only Deskbar's automatic roads; Petre's own (typed, user-start, user-comment, user-open, user-message, the digest's
    // UsersOwn) never go through it. Measured that day: the storm at 17:09 counted 5 reloads worth 0.7 points, from
    // sessions he had typed into, and held three of Deskbar's queued tasks until 17:40 at 56% of the window. Holding
    // Deskbar's queue for reloads it did not cause stops nothing that made them, so the user's own reloads only show in the
    // words, not in the count. The digest's "cold reloads" line still counts every reload in the burst, his included.
    //
    // NOR EXPECTED REWRITES (Deskbar task 55a27e9a). The same storm at 17:09 on 2026-12-12, read call by call: four of the
    // five were subagents a parent sent review fixes to after an idle stretch (143K, 163K, 167K and 267K written), and the
    // fifth the first call after an auto-compaction (368K down to 57K, then 114K written). A subagent writes its context to
    // the 5-minute cache (measured: ephemeral_5m only, every subagent call that day), so any parent that resumes one after
    // a review rewrites it whole, and the call after a compact_boundary writes the new, smaller context by design. Neither
    // is a context gone cold that a hold could save, so both are named in the words and left out of the count
    // (AlarmInput.Rewrites, filled by UsageReader.RewritesOf).
    static AlarmCheck ReloadStorm(AlarmInput input, double? threshold)
    {
        var reloads = input.Calls
            .Where(c => c.Call.At > input.At - ReloadSpan && c.Call.At <= input.At && c.Call.Written >= UsageDigest.ReloadTokens)
            // One call once, as the ledger keeps it (UsageLedger): a session whose transcripts sit in two project folders,
            // or a fork's copied calls, list the same call twice in Calls.
            .DistinctBy(c => c.Call.Key)
            .ToList();
        var rewrites = input.Rewrites ?? new HashSet<string>();
        var expected = reloads.Count(c => rewrites.Contains(c.Call.Key));
        var cold = reloads.Where(c => !rewrites.Contains(c.Call.Key)).ToList();
        var own = cold.Count(c => !UsageDigest.UsersOwn.Contains(c.Cause));
        var yours = cold.Count - own;
        var notCounted = new[]
            {
                yours > 0 ? Inv($"{yours} more from turns you started") : "",
                expected > 0 ? Inv($"{expected} subagent or compaction writes") : "",
            }
            .Where(part => part.Length > 0)
            .ToList();
        return new(UsageSignal.ReloadStorm, own, threshold,
            Inv($"{own} cold reloads of {UsageDigest.ReloadTokens / 1000}K tokens or more in 10 minutes from Deskbar's own wakes")
            + (notCounted.Count > 0 ? $" ({string.Join(", ", notCounted)}, not counted)" : ""));
    }

    // The session that spent most in the last 15 minutes, its subagents included (their calls are the session's).
    //
    // NOT A SINGLE COLD RESUME THE USER TYPED (Deskbar-reports #188). One prompt into a session idle for two hours wrote its
    // whole context to the cache again, about 400K tokens, and that one call was the "runaway". It is the price of coming
    // back to a large session, paid once, and nothing is running away. So a session's one cold reload in a turn the user
    // started is named in the words and left out of the sum, while everything the turn spends after it still counts. Two
    // or more in 15 minutes all count: a context that keeps going cold is what this signal is for.
    static AlarmCheck Runaway(AlarmInput input, double? threshold) =>
        input.Calls.Where(c => c.Call.At > input.At - BurnSpan && c.Call.At <= input.At)
            .GroupBy(c => c.SessionId, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var resumed = SingleColdResume(g.ToList(), input);
                // One call once, as in ReloadStorm: counted twice, a session in two project folders spent double here.
                var spent = g.Select(c => c.Call).DistinctBy(call => call.Key)
                    .Where(call => resumed.Map(r => r.Key != call.Key).GetValueOrDefault(true));
                return (Session: g.Key, Resumed: resumed, Points: UsageReckoning.PointsOf(spent, input.Rate));
            })
            .OrderByDescending(s => s.Points)
            .TryFirst()
            .Match(
                worst => new AlarmCheck(UsageSignal.Runaway, worst.Points, threshold,
                    Inv($"one session spent {worst.Points:0.0} points in 15 minutes ({Short(worst.Session)}){Priced(input.Rate)}")
                    + worst.Resumed.Map(r => Inv($", besides one cold reload of {r.Written / 1000}K tokens in a turn you started, not counted")).GetValueOrDefault("")),
                () => new AlarmCheck(UsageSignal.Runaway, 0, threshold, "no session spent anything in 15 minutes"));

    // The one cold reload among a session's calls that the user's own turn made; none when there is none, or more than one.
    // Cold means it wrote more of its prompt than it read (ResumeCompaction.WasCold), and a resume comes after an idle
    // stretch: a small warm session that reads a large file writes as much too, but between its other calls, and that is
    // ordinary spending. A subagent's write or the one after a compaction (AlarmInput.Rewrites) is no resume.
    // One of Deskbar's keep-warm pings that missed the cache reads as the user's turn here, since the wake ledger has no
    // entry for a ping (only the audit corrects that, from the usage log). It is one reload all the same, and rare: 2 of
    // 924 keep-warm lines on the machine measured on 2026-12-22.
    static Maybe<UsageCall> SingleColdResume(IReadOnlyList<DigestCall> calls, AlarmInput input)
    {
        var reloads = calls
            .Where(c => UsageDigest.UsersOwn.Contains(c.Cause) && c.Call.Written >= UsageDigest.ReloadTokens
                && ResumeCompaction.WasCold(c.Call) && input.Rewrites?.Contains(c.Call.Key) != true)
            // One call once, as in ReloadStorm: a session in two project folders lists the same call twice.
            .DistinctBy(c => c.Call.Key)
            .Take(2)
            .ToList();
        // Idle is judged over all the session's calls the alarm was given (LookBack), not only the last 15 minutes'.
        // A compaction Claude Code starts beside the reload can come back first, and is no sign the session was at work.
        bool AfterIdle(DigestCall reload) => !input.Calls.Any(c =>
            !c.Call.Compaction && string.Equals(c.SessionId, reload.SessionId, StringComparison.OrdinalIgnoreCase)
            && c.Call.At < reload.Call.At && reload.Call.At - c.Call.At < ResumeIdle);
        return reloads is [var only] && AfterIdle(only) ? Maybe.From(only.Call) : Maybe<UsageCall>.None;
    }

    /// <summary>
    /// The wakes of Deskbar's own issued in the last <see cref="EmptySpan"/> that ended within UsageDigest.EmptyWakeCalls
    /// calls and still cost <see cref="EmptyWakePoints"/> or more: the digest's rule (Petre's own causes are no waste of
    /// Deskbar's, and a wake whose last call is under UsageDigest.StillWorking old may still be working), in points.
    /// </summary>
    public static IReadOnlyList<(string SessionId, DateTimeOffset WokenAt, int Calls, double Points)> EmptyWakesOf(AlarmInput input) =>
        input.Calls
            // Deskbar's own as the digest and the audit read it (UsageAudit.SideOf: the manager's relay is the user's).
            // A compaction's own call is no step of the wake, and its price is not the wake's either.
            .Where(c => c.WokenAt.HasValue && !c.Call.Compaction && UsageAudit.SideOf(c.Cause) == AuditSide.Deskbar)
            .GroupBy(c => (c.SessionId, WokenAt: c.WokenAt.Value))
            .Where(g => g.Key.WokenAt >= input.At - EmptySpan && g.Key.WokenAt <= input.At)
            // One call once, as in Runaway.
            .Select(g => (g.Key, Calls: g.DistinctBy(c => c.Call.Key).ToList()))
            .Select(g => (g.Key.SessionId, g.Key.WokenAt, Calls: g.Calls.Count, Last: g.Calls.Max(c => c.Call.At),
                FollowUps: g.Calls.Count(c => c.FollowUp), Points: UsageReckoning.PointsOf(g.Calls.Select(c => c.Call), input.Rate)))
            // The one empty-wake rule the digest and the audit use too (report #159); its "a point" is EmptyWakePoints.
            .Where(w => UsageDigest.IsEmpty(w.Calls, w.Points / EmptyWakePoints, w.FollowUps, w.Last, input.At))
            .Select(w => (w.SessionId, w.WokenAt, w.Calls, w.Points))
            .ToList();

    static AlarmCheck EmptyWakes(AlarmInput input, double? threshold)
    {
        var empty = EmptyWakesOf(input);
        return new(UsageSignal.EmptyWakes, empty.Count, threshold,
            Inv($"{empty.Count} of Deskbar's own wakes in 30 minutes ended within {UsageDigest.EmptyWakeCalls} calls at a point or more each ({empty.Sum(w => w.Points):0.0} points)"));
    }

    // The latest reading, while its window has not reset and more than 90 minutes are left: a refusal reads 100, any other
    // its share used. Nothing (0) once the reset is near, when running into the limit is no surprise.
    static AlarmCheck EarlyLimit(AlarmInput input, double? threshold) =>
        input.Readings.OrderBy(r => r.ReadAt).TryLast()
            .Where(latest => !latest.ResetBy(input.At) && latest.ResetsAt - input.At > EarlyBy)
            .Match(
                latest => new AlarmCheck(UsageSignal.EarlyLimit, latest.Allows ? Points(latest) : 100, threshold,
                    latest.Allows
                        ? Inv($"{Points(latest):0}% used with {Left(latest.ResetsAt - input.At)} to the reset")
                        : $"the limit refused with {Left(latest.ResetsAt - input.At)} to the reset"),
                () => new AlarmCheck(UsageSignal.EarlyLimit, 0, threshold, "no reading far from its reset"));

    /// <summary>
    /// The points the window's two latest allowed readings rose beyond what this machine spent between them (none, 0, below
    /// zero: the transcripts explain it all, or over-explain it at one-point resolution), with both readings.
    /// </summary>
    public static Maybe<(double Points, UsageWindow From, UsageWindow To, double Explained)> SpentElsewhereOf(AlarmInput input)
    {
        var allowed = input.Readings.Where(r => r.Allows && !r.ResetBy(input.At)).OrderBy(r => r.ReadAt).ToArray();
        if (allowed.Length < 2 || !UsageReckoning.SameWindowAs(allowed[^2], allowed[^1])) return Maybe<(double, UsageWindow, UsageWindow, double)>.None;
        var (from, to) = (allowed[^2], allowed[^1]);
        var explained = UsageReckoning.PointsOf(input.Ledger.Units(from.ReadAt, to.ReadAt), input.Rate);
        return (Math.Max(0, Points(to) - Points(from) - explained), from, to, explained);
    }

    static AlarmCheck SpentElsewhere(AlarmInput input, double? threshold) =>
        SpentElsewhereOf(input).Match(
            found => new AlarmCheck(UsageSignal.SpentElsewhere, found.Points, threshold,
                Inv($"the reading rose {Points(found.To) - Points(found.From):0} points between {Clock(found.From.ReadAt)} and {Clock(found.To.ReadAt)} UTC, this machine's transcripts explain {found.Explained:0.0}")),
            () => new AlarmCheck(UsageSignal.SpentElsewhere, 0, threshold, "fewer than two readings of the window to compare"));

    // --- trips ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// What a check trips, given which signals were tripped before it: a UsageTrip for each signal that is tripped now and
    /// was not, and the set tripped now (to hand to the next check). A signal that stays tripped trips once.
    /// </summary>
    public static (IReadOnlyList<UsageTrip> Trips, IReadOnlySet<UsageSignal> Tripped) Step(IReadOnlySet<UsageSignal> before,
        IReadOnlyList<AlarmCheck> checks, DateTimeOffset at)
    {
        var tripped = checks.Where(check => check.Tripped).ToList();
        return (tripped.Where(check => !before.Contains(check.Signal)).Select(check => TripOf(check, at)).ToList(),
            tripped.Select(check => check.Signal).ToImmutableHashSet());
    }

    /// <summary>The trip a check makes: its signal's name and its numbers in words, as the investigator's title takes them.</summary>
    public static UsageTrip TripOf(AlarmCheck check, DateTimeOffset at) => new(at, Name(check.Signal), check.Summary, check.Rate);

    /// <summary>`usage-alarm test <signal>`: the trip a signal makes by hand, for the live check (no burst needed).</summary>
    public static UsageTrip Test(UsageSignal signal, DateTimeOffset at) =>
        new(at, Name(signal), "tripped by hand with usage-alarm test");

    // --- words ---------------------------------------------------------------------------------------------------------

    /// <summary>`deskbar.cmd usage-alarm`'s line for one signal: "fast-burn: 3.2 points in 15 minutes (trips at 15)".</summary>
    public static string Describe(AlarmCheck check) =>
        $"{Name(check.Signal)}: {check.Summary} ({(check.Threshold is { } threshold ? Inv($"trips at {threshold:0.##}") : "off")}{(check.Tripped ? ", TRIPPED" : "")})";

    /// <summary>The trace line of a check that trips or clears something, or of a sum with anything tripped.</summary>
    public static string TraceLine(IReadOnlyList<AlarmCheck> checks, IReadOnlyList<UsageTrip> trips) =>
        "usage alarm: " + (trips.Count > 0 ? $"tripped {string.Join(", ", trips.Select(t => t.Signal))}; " : "")
        + string.Join("; ", checks.Select(check => Inv($"{Name(check.Signal)} {check.Value:0.0}{(check.Tripped ? "!" : "")}")));

    // --- helpers -------------------------------------------------------------------------------------------------------

    // Said after a figure priced at the default rate, which no window has measured and which can be several times off
    // (Deskbar task 4ac85cbd: $1.18 against the window's $3.4 after a restart), so the investigator and the trip's title
    // tell such a figure from a measured one. The rate of the window before is said too: it was measured, but not here. A
    // rate raised to the default (UsageReckoning.Counting) is the default. Empty at a rate this window taught.
    static string Priced(ReckoningRate rate) =>
        rate.Source == UsageReckoning.Default.Source || rate.Source == UsageReckoning.Floored ? ", at the default rate"
        : rate.Source == UsageReckoning.FromBefore ? ", at the rate of the window before"
        : "";

    // A reading in points, to the hundredth (UsageReckoning does the same).
    static double Points(UsageWindow window) => Math.Round(window.Utilization * 100, 2);

    static string Left(TimeSpan left) =>
        left.TotalHours >= 1 ? Inv($"{(int)left.TotalHours} h {left.Minutes} min") : Inv($"{(int)left.TotalMinutes} min");

    static string Clock(DateTimeOffset at) => at.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);

    static string Short(string sessionId) => sessionId.Length > 8 ? sessionId[..8] : sessionId;

    static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
