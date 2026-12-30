using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// DEAD RECKONING BETWEEN READINGS (step 2 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md, section "2. Dead
// reckoning"; Deskbar task f299805b). The usage meter (UsageMeter, step 1) reads the account's five-hour window once a
// minute at most, at one percent resolution. Between readings Deskbar works the figure out from what this machine's
// transcripts say was spent since the last reading, at a rate (k) learned from the readings themselves. Nothing decides on
// it yet: step 3's pace is the first user. Until then it is shown by `deskbar.cmd usage` and written to the trace, which is
// step 0's measurement (is k stable from window to window and across models, and what does one busy session burn).
//
// THE UNIT IS API DOLLARS WITHOUT CACHE READS, not plain dollars as the design first said. Measured on 2026-11-29 over the
// day's 61 readings and 14,980 calls (58 intervals in three windows, a least-squares fit through the origin):
//     plain API dollars                 0.52 points a dollar  R² 0.897
//     dollars without cache reads       0.84 points a dollar  R² 0.912   short-span spread (CV) 0.09 to 0.13
//     cache-write tokens                8.2 points a million  R² 0.905   CV 0.14 to 0.15
//     write and output tokens           7.3 points a million  R² 0.910
// and a three-term fit put cache reads at 0.022 points a million tokens: the meter barely counts them, while 553M of them
// were a third of the day's plain dollars. Tokens alone do not tell models apart (Fable moved the meter about three times
// as much per written token as Opus), dollars do (Opus 0.88, Fable 0.84 points a dollar). So the unit is the call's
// dollars less its cache reads (UsageSpend.Units), and that day's k was 1/0.85, about $1.18 a point (Default). Until a window has
// readings far enough apart to learn its own, k is the higher Start. The fit script was fit.py in that session's job folder; the trace lines
// below carry every component (dollars with and without reads, written, output and read tokens, per model) so step 0 can
// refit any other unit offline.
//
// THE RATE (k, dollars a point) is learned per five-hour window, from its widest span of readings at least 30 minutes and
// 5 points apart: with one-percent resolution a shorter span says little. Until the window has such a span the rate learned
// in the window before is used, and before any Start. A refused reading (the limit holds) is left out: it reads
// 100% whatever was spent. A rate under MinRate is not learned either (Deskbar-reports #103): it means this machine's
// spend explains almost none of the points the meter moved, so the points came from use it cannot see (claude.ai,
// another computer), and pricing this machine's next call at it turns cents into a hundred points. The window's readings and the rate of the window before are kept in state.json
// (ReckoningMemory), so a restart learns the rate again on its first sum instead of falling back to the default.
//
// THE ESTIMATE is the latest reading plus what was spent since it, divided by the rate. Each reading resets it, so drift
// from use this machine cannot see (claude.ai, other computers) lasts one interval at most. Past the window's reset it is
// what was spent since the reset.
//
// THE BURN AND perBusy (section 3 of the design). The burn is points an hour over the span the busy samples cover (up to
// an hour), and perBusy is that burn divided by the average number of busy sessions over the same span, the manager and
// Petre's own sessions included in both, since both spend from the meter. Both stay empty until the samples cover
// MinBusySpan, and perBusy while fewer than half a session was busy on average (a quiet hour would divide by nearly zero).
//
// PER SESSION, its last call (time, prompt size, model) and the cache lifetime of the last call that wrote to the cache (a
// call that only read says nothing about the lifetime). Read from the session's own transcript, its subagents' left out:
// a resume reloads the session's context, not a subagent's. Step 4's reload cost and the keep-warm design
// (docs/superpowers/specs/2026-11-29-keep-warm-while-held-design.md) read it.
//
// A PURE CLASS: calls, readings, samples and "now" in, numbers and words out. ClaudeSessions (ClaudeSessions.Reckoning.cs)
// reads the transcripts every 30 seconds while sessions run and keeps the result in memory only.

/// <summary>What a stretch of calls spent, in every part the meter might weigh (see the header).</summary>
/// <param name="Dollars">At API list prices, everything included.</param>
/// <param name="ReadDollars">The part of <paramref name="Dollars"/> that paid for cache reads.</param>
public sealed record UsageSpend(decimal Dollars, decimal ReadDollars, long Written, long Output, long Read, long Input)
{
    public static readonly UsageSpend None = new(0m, 0m, 0, 0, 0, 0);

    /// <summary>The unit the meter is reckoned in: API dollars without cache reads (see the header for why).</summary>
    public decimal Units => Dollars - ReadDollars;

    public static UsageSpend Of(IEnumerable<UsageCall> calls) =>
        calls.Aggregate(None, (sum, call) => sum.Plus(new UsageSpend(call.Dollars, ClaudePrices.ReadDollarsOf(call),
            call.Written, call.Output, call.Read, call.Input)));

    public UsageSpend Plus(UsageSpend other) =>
        new(Dollars + other.Dollars, ReadDollars + other.ReadDollars, Written + other.Written, Output + other.Output,
            Read + other.Read, Input + other.Input);
}

/// <summary>Every call this machine made over the reckoning's look-back, each once, in time order.</summary>
public sealed class UsageLedger
{
    readonly IReadOnlyList<UsageCall> calls;

    /// <summary>The calls given, deduplicated by key (a fork repeats its parent's lines) and sorted by time.</summary>
    public UsageLedger(IEnumerable<UsageCall> calls) =>
        this.calls = calls.DistinctBy(call => call.Key).OrderBy(call => call.At).ToArray();

    public static readonly UsageLedger Empty = new([]);

    public int Count => calls.Count;

    /// <summary>The calls made after <paramref name="after"/> up to and including <paramref name="upTo"/>.</summary>
    public IEnumerable<UsageCall> Between(DateTimeOffset after, DateTimeOffset upTo) =>
        calls.Where(call => call.At > after && call.At <= upTo);

    public UsageSpend Spend(DateTimeOffset after, DateTimeOffset upTo) => UsageSpend.Of(Between(after, upTo));

    /// <summary>The reckoning's units spent after one moment up to another.</summary>
    public decimal Units(DateTimeOffset after, DateTimeOffset upTo) => Spend(after, upTo).Units;
}

/// <summary>The dollars (without cache reads) that make one point of the five-hour window, and where the figure came from.</summary>
/// <param name="DollarsPerPoint">k, in the reckoning's unit.</param>
/// <param name="Source">In words: "learned over 52 min and 9 points", "learned in the window before", "the default".</param>
public sealed record ReckoningRate(decimal DollarsPerPoint, string Source);

/// <summary>
/// What the reckoning needs to learn its rate again after Deskbar restarts, kept in state.json (AppState.ReckoningMemory).
/// </summary>
/// <remarks>
/// Deskbar task 4ac85cbd: on 2026-12-12 Deskbar restarted at 10:45, the readings and both rates were in memory only, and
/// the rate fell back to the default $1.18 a point while the window's own was about $3.4. The usage alarm priced at the
/// default for half an hour and tripped fast burn twice (16.1 and 15.0 points in 15 minutes) while the meter rose about
/// 6 and 4. The transcripts are summed again after a restart (the ledger covers the whole window), so only the readings
/// and the rate of the window before need keeping.
/// </remarks>
/// <param name="Readings">The latest window's readings, compacted (UsageReckoning.Remember): the first reading of each
/// figure and the latest, which is all Learn reads.</param>
/// <param name="Before">The rate the window before taught, if any; after an account switch, the one the account now signed in
/// taught when it was last used (AppState.UsageAccountRates).</param>
/// <param name="Carried">The rate a later window inherits: this window's own if it taught one, else
/// <paramref name="Before"/>. Restored when the window has reset while Deskbar was closed, because its calls are then
/// past the look-back and it cannot be learned again.</param>
public sealed record ReckoningMemory(IReadOnlyList<UsageWindow> Readings, ReckoningRate? Before, ReckoningRate? Carried);

/// <summary>A session's last call, for the reload cost (pacing step 4) and keep-warm.</summary>
/// <param name="At">When the session's own transcript last recorded a call.</param>
/// <param name="Prompt">That call's whole prompt (input, written and read): what a reload would send.</param>
/// <param name="Model">That call's model.</param>
/// <param name="CacheLifetime">The lifetime of the last call that wrote to the cache (5 minutes or an hour); null when
/// none of the calls read wrote any.</param>
public sealed record SessionLastCall(DateTimeOffset At, long Prompt, string Model, TimeSpan? CacheLifetime);

/// <summary>One moment's dead reckoning, kept in memory by ClaudeSessions and shown by `deskbar.cmd usage`.</summary>
/// <param name="At">When it was worked out.</param>
/// <param name="Percent">The five-hour window's estimated share used now; null without a reading.</param>
/// <param name="Rate">The rate the estimate used.</param>
/// <param name="BurnPerHour">Points an hour over <paramref name="BusySpan"/>; null until it covers MinBusySpan.</param>
/// <param name="AverageBusy">The busy sessions on average over <paramref name="BusySpan"/>, the manager included.</param>
/// <param name="BusySpan">How far back the busy samples reach, up to an hour.</param>
/// <param name="PerBusy">Points an hour one busy session spends; null too while under half a session was busy.</param>
/// <param name="Calls">How many calls the ledger holds.</param>
/// <param name="Sessions">Each session's last call, by session id.</param>
public sealed record UsageEstimate(
    DateTimeOffset At, double? Percent, ReckoningRate Rate, double? BurnPerHour, double? AverageBusy, TimeSpan BusySpan,
    double? PerBusy, int Calls, IReadOnlyDictionary<string, SessionLastCall> Sessions);

/// <summary>A count of busy Claude sessions at one moment, taken on each poll.</summary>
public sealed record BusySample(DateTimeOffset At, int Busy);

public static class UsageReckoning
{
    /// <summary>
    /// The rate the alarm, the digest and the audit count at while nothing higher was learned (<see cref="Counting"/>):
    /// 1/0.85 points a dollar, measured 2026-11-29 (see the header). The estimate and the pace start from <see cref="Start"/>.
    /// </summary>
    /// <remarks>
    /// Left at $1.18 when Start was split off (Deskbar task d93834c0): the alarm's thresholds were set in these points, and
    /// at $1.90 the burst of 2026-11-29 they were set for would no longer trip fast burn (UsageAlarmTests' Morning).
    /// </remarks>
    public static readonly ReckoningRate Default = new(1.18m, "the default");

    /// <summary>
    /// The rate the estimate, the pace and the reload spread start from before the signed-in account has taught one.
    /// </summary>
    /// <remarks>
    /// Deskbar task d93834c0: they started from Default, and after an account switch on 2026-12-30 that priced a session at
    /// 11.3 points an hour, which held the pace at 1 for 37 minutes; the account then taught $4.01 and the same work read
    /// about 3. The 42 windows in Counting's remarks taught $1.90 to $3 where the machine had them mostly to itself. This is
    /// the low end of those, so an account not known yet is still paced carefully.
    /// </remarks>
    public static readonly ReckoningRate Start = new(1.90m, "a starting guess, nothing learned yet");

    /// <summary>The source of a rate this window has not taught yet, carried over from the account's window before, which after a
    /// switch back to it may be days old (RateFor).</summary>
    public const string FromBefore = "learned in the window before";

    /// <summary>A span of readings must be at least this long to teach a rate.</summary>
    public static readonly TimeSpan LearnSpan = TimeSpan.FromMinutes(30);

    /// <summary>A span of readings must move at least this many points to teach a rate.</summary>
    public const double LearnPoints = 5;

    /// <summary>
    /// The lowest rate a window may teach, or carry over from the window before: under it the points came mostly from
    /// use this machine cannot see, and the rate is set aside (the window before's or Start is used instead).
    /// </summary>
    /// <remarks>
    /// Deskbar-reports #103, 2026-12-13 on IT-PC094: the meter rose from 4% at 07:44 to 12% at 08:38 (UTC) while this
    /// machine ran only keep-warm pings, a few cents. The window learned about a fifth of a cent a point, and the manager's
    /// next turn (about $0.70 of 1-hour cache writes) reckoned as 153 points: the estimate read 165.8% while the meter
    /// read 13%, and fast burn and runaway tripped. Every rate learned from this machine's own work has been $1.20 to
    /// $3.40 a point (the default $1.18, a window's $2.88 and $3.31 in state.json), so half a dollar leaves room under
    /// the lowest of them while still refusing a rate a hundred times too low. Other use only ever pulls a learned rate
    /// DOWN (it adds points, never dollars), so there is no matching ceiling.
    /// </remarks>
    public const decimal MinRate = 0.50m;

    /// <summary>Whether a rate is high enough to reckon with (see <see cref="MinRate"/>).</summary>
    public static bool Plausible(ReckoningRate rate) => rate.DollarsPerPoint >= MinRate;

    /// <summary>The source of a rate <see cref="Counting"/> raised to the default.</summary>
    public const string Floored = "the default; the learned rate is lower, which usually means something else spent from the window too";

    /// <summary>
    /// The rate spending is SHOWN and judged at: the usage alarm's points, its task's title, the digest and the audit under
    /// it (Deskbar-reports #201). It is the reckoning's rate, never below the default.
    /// </summary>
    /// <remarks>
    /// The estimate and the pace keep the learned rate as it is, because they predict the meter, and other computers move
    /// the meter too. What a session here spent is another question: use elsewhere only pulls a learned rate down (MinRate's
    /// remarks), and each dollar here then reads as several points. Measured on IT-PC094 over 42 windows, 2026-12-12 to
    /// 12-25: busy windows it had mostly to itself taught $1.90 to $3 a point, while one shared with another computer
    /// taught $0.51 (85 points on $44), so 6.8 points in an alarm could be under 3 on the meter.
    /// </remarks>
    // A rate an account taught before a switch away from it counts as it is, like any rate carried from the window before.
    // Start is a guess and not a learned rate, so it counts as Default, as a rate not learned yet did before the two were split.
    public static ReckoningRate Counting(ReckoningRate rate) =>
        rate == Start ? Default
        : rate.DollarsPerPoint < Default.DollarsPerPoint ? new(Default.DollarsPerPoint, Floored) : rate;

    /// <summary>What calls cost in points at a rate: their dollars without cache reads (UsageSpend.Units) over it.</summary>
    public static double PointsOf(IEnumerable<UsageCall> calls, ReckoningRate rate) => PointsOf(UsageSpend.Of(calls).Units, rate);

    /// <summary>A rate in words: "$2.10 a point (learned over 52 min and 9 points)".</summary>
    public static string Words(ReckoningRate rate) => $"{Dollars(rate.DollarsPerPoint)} a point ({rate.Source})";

    /// <summary>How long the five-hour window is: a window's start is its reset less this.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(5);

    /// <summary>The burn and perBusy look back this far.</summary>
    public static readonly TimeSpan BurnSpan = TimeSpan.FromHours(1);

    /// <summary>The busy samples must reach back this far before the burn and perBusy are given.</summary>
    public static readonly TimeSpan MinBusySpan = TimeSpan.FromMinutes(10);

    /// <summary>Under this many busy sessions on average, perBusy is not given.</summary>
    public const double MinAverageBusy = 0.5;

    /// <summary>
    /// Two readings belong to one window when their reset moments are this close: an early reset (Anthropic lifting the
    /// limit) gives a new reset hours away, and the event's own figure is whole seconds.
    /// </summary>
    public static readonly TimeSpan SameWindow = TimeSpan.FromMinutes(2);

    /// <summary>Whether two five-hour readings are of the same window.</summary>
    public static bool SameWindowAs(UsageWindow one, UsageWindow other) =>
        (one.ResetsAt - other.ResetsAt).Duration() <= SameWindow;

    /// <summary>The furthest back the transcripts are ever read: a whole window and the burn's hour.</summary>
    public static readonly TimeSpan MaxLookBack = Window + BurnSpan;

    /// <summary>
    /// How far back the transcripts are needed: the start of the latest reading's window, or an hour back for the burn,
    /// whichever is earlier, but never more than MaxLookBack; five hours back while nothing was read. Past the reset the
    /// window's start stays the mark, so its calls are kept for an hour after it (a reading of the new window usually
    /// lands within a minute of the reset), and a reading from days ago (state.json after a long time away) does not
    /// make the first sum read days of transcripts.
    /// </summary>
    public static DateTimeOffset LookBack(UsageWindow? fiveHour, DateTimeOffset now) =>
        fiveHour is null
            ? now - Window
            : new[] { new[] { fiveHour.ResetsAt - Window, now - BurnSpan }.Min(), now - MaxLookBack }.Max();

    /// <summary>
    /// The rate the window's readings teach: units spent over its widest span of allowed readings at least LearnSpan and
    /// LearnPoints apart, ending at its latest allowed reading, divided by the points it moved. None while no span is wide
    /// enough, or nothing was spent over it on this machine.
    /// </summary>
    public static Maybe<ReckoningRate> Learn(IReadOnlyList<UsageWindow> readings, UsageLedger ledger)
    {
        var allowed = readings.Where(r => r.Allows).OrderBy(r => r.ReadAt).ToArray();
        if (allowed.Length < 2) return Maybe<ReckoningRate>.None;
        var latest = allowed[^1];
        return allowed.TryFirst(r => latest.ReadAt - r.ReadAt >= LearnSpan && Points(latest) - Points(r) >= LearnPoints - 1e-9)
            .Bind(first =>
            {
                var units = ledger.Units(first.ReadAt, latest.ReadAt);
                var points = Points(latest) - Points(first);
                return units > 0m
                    ? Maybe.From(new ReckoningRate(units / (decimal)points,
                        Inv($"learned over {(int)(latest.ReadAt - first.ReadAt).TotalMinutes} min and {points:0} points")))
                    : Maybe<ReckoningRate>.None;
            })
            // Too low a rate says the points were spent elsewhere, not what this machine's dollars buy (MinRate).
            .Where(Plausible);
    }

    /// <summary>
    /// The rate to reckon with: the window's own, else the one learned in the window before, else Start.
    /// </summary>
    public static ReckoningRate RateFor(IReadOnlyList<UsageWindow> readings, UsageLedger ledger, Maybe<ReckoningRate> before) =>
        RateFor(Learn(readings, ledger), before);

    /// <summary>The same, given what the window taught (ClaudeSessions keeps it while its ledger covers the window).</summary>
    /// <remarks>
    /// Both are held to MinRate here as well as in Learn: a state.json written before that floor existed can carry a rate
    /// learned from someone else's points into the next window (ReckoningMemory's Before and Carried).
    /// </remarks>
    public static ReckoningRate RateFor(Maybe<ReckoningRate> own, Maybe<ReckoningRate> before) =>
        own.Where(Plausible)
            .Or(() => before.Where(Plausible).Map(rate => rate with { Source = FromBefore }))
            .GetValueOrDefault(Start);

    // --- across a restart (ReckoningMemory, Deskbar task 4ac85cbd) ----------------------------------------------------------

    /// <summary>
    /// What to keep in state.json: the window's readings compacted to the first of each figure (with whether it allowed
    /// requests) and the latest, the rate of the window before, and the rate a later window would inherit.
    /// </summary>
    // Compacting loses nothing Learn needs: it takes the EARLIEST reading far enough back from the latest, and the first
    // reading of a figure is earlier than its repeats with the same points, so it is the one Learn would have picked. It
    // keeps state.json to a reading per point moved (about a hundred a window) instead of one a minute.
    public static ReckoningMemory Remember(IReadOnlyList<UsageWindow> readings, Maybe<ReckoningRate> learned, Maybe<ReckoningRate> before) =>
        new(readings
                .Where((reading, i) => i == 0 || i == readings.Count - 1
                    || reading.Percent != readings[i - 1].Percent || reading.Allows != readings[i - 1].Allows)
                .ToList(),
            before.GetValueOrDefault(),
            learned.Or(before).GetValueOrDefault());

    /// <summary>
    /// What a start picks up from <paramref name="memory"/>: the window's readings and the rate of the window before when
    /// the window is still running at <paramref name="now"/>; when it has reset, no readings and the rate it would have
    /// handed on. Nothing from a state.json without it.
    /// </summary>
    /// <remarks>
    /// A rate under MinRate is dropped here, so a state.json written before that floor (Deskbar-reports #103) neither
    /// hides a good Before behind a bad Carried nor keeps handing the bad one on through Remember.
    /// </remarks>
    public static (IReadOnlyList<UsageWindow> Readings, Maybe<ReckoningRate> Before) Restore(ReckoningMemory? memory, DateTimeOffset now) =>
        memory switch
        {
            null => ([], Maybe<ReckoningRate>.None),
            { Readings: [.., var latest] } when !latest.ResetBy(now) => (memory.Readings, PlausibleOf(memory.Before)),
            _ => ([], PlausibleOf(memory.Carried).Or(() => PlausibleOf(memory.Before))),
        };

    // A stored rate as a Maybe, none when absent or under MinRate.
    static Maybe<ReckoningRate> PlausibleOf(ReckoningRate? rate) =>
        rate is null ? Maybe<ReckoningRate>.None : Maybe.From(rate).Where(Plausible);

    /// <summary>
    /// The five-hour window's estimated share used at <paramref name="now"/>: the reading plus what was spent since, or
    /// past its reset what was spent since the reset, at most a window back (the window after it began at its first
    /// call, which may be hours later). None without a reading.
    /// </summary>
    public static Maybe<double> Percent(UsageWindow? fiveHour, ReckoningRate rate, UsageLedger ledger, DateTimeOffset now) =>
        fiveHour is null ? Maybe<double>.None
        : fiveHour.ResetBy(now) ? PointsOf(ledger.Units(new[] { fiveHour.ResetsAt, now - Window }.Max(), now), rate)
        : Points(fiveHour) + PointsOf(ledger.Units(fiveHour.ReadAt, now), rate);

    /// <summary>The busy samples of the last BurnSpan (older ones are no longer needed).</summary>
    public static IReadOnlyList<BusySample> Recent(IEnumerable<BusySample> samples, DateTimeOffset now) =>
        samples.Where(sample => now - sample.At <= BurnSpan).ToArray();

    /// <summary>The whole estimate at <paramref name="now"/>, at the rate given (RateFor).</summary>
    /// <param name="sessions">Each session's own calls, by session id.</param>
    public static UsageEstimate Reckon(DateTimeOffset now, UsageWindow? fiveHour, ReckoningRate rate, UsageLedger ledger,
        IReadOnlyList<BusySample> samples, IReadOnlyDictionary<string, IReadOnlyList<UsageCall>> sessions)
    {
        var recent = Recent(samples, now);
        var span = recent.Count == 0 ? TimeSpan.Zero : now - recent.Min(sample => sample.At);
        var covered = span >= MinBusySpan;
        var burn = covered ? PointsOf(ledger.Units(now - span, now), rate) / span.TotalHours : (double?)null;
        var busy = recent.Count == 0 ? (double?)null : recent.Average(sample => sample.Busy);
        var perBusy = burn is { } b && busy is >= MinAverageBusy ? b / busy.Value : (double?)null;
        return new UsageEstimate(now, OrNull(Percent(fiveHour, rate, ledger, now)), rate, burn, busy, span, perBusy,
            ledger.Count, sessions.Select(pair => (pair.Key, Last: LastCallOf(pair.Value)))
                .Where(pair => pair.Last.HasValue).ToDictionary(pair => pair.Key, pair => pair.Last.Value));
    }

    /// <summary>
    /// A session's last call and the cache lifetime of its last call that wrote to the cache, or none without calls.
    /// </summary>
    public static Maybe<SessionLastCall> LastCallOf(IReadOnlyList<UsageCall> calls) =>
        calls.OrderBy(call => call.At).TryLast().Map(last => new SessionLastCall(last.At, last.Prompt, last.Model,
            OrNull(calls.Where(call => call.Written > 0).OrderBy(call => call.At).TryLast()
                .Map(write => write.Written1h > 0 ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(5)))));

    // --- words ---------------------------------------------------------------------------------------------------------

    /// <summary>`deskbar.cmd usage`'s line for the estimate.</summary>
    public static string Summary(UsageEstimate estimate, DateTimeOffset now) =>
        string.Join("; ", new[]
        {
            estimate.Percent is { } percent ? Inv($"reckoned {percent:0.0}% now") : "nothing read to reckon from",
            $"{Dollars(estimate.Rate.DollarsPerPoint)} a point without cache reads ({estimate.Rate.Source})",
            estimate.BurnPerHour is { } burn
                ? Inv($"burning {burn:0.0} points an hour over {(int)estimate.BusySpan.TotalMinutes} min, {estimate.AverageBusy:0.0} sessions busy on average")
                : $"no burn rate until {(int)MinBusySpan.TotalMinutes} min of busy samples",
            estimate.PerBusy is { } perBusy ? Inv($"{perBusy:0.0} points an hour a busy session") : "",
            $"summed {Ago(now - estimate.At)}",
        }.Where(part => part.Length > 0));

    /// <summary>
    /// Step 0's trace line for one reading, written once the transcripts are summed past it: what the reckoning said just
    /// before the reading against what it read, every component spent since the reading before (so any unit can be refit
    /// offline), the spend per model, the rate before and after it, and the burn and perBusy at that moment.
    /// </summary>
    /// <param name="earlier">The window's readings before this one, oldest first.</param>
    public static string TraceLine(UsageWindow reading, IReadOnlyList<UsageWindow> earlier, Maybe<ReckoningRate> before,
        UsageLedger ledger, UsageEstimate estimate, TimeZoneInfo zone)
    {
        var rateBefore = RateFor(earlier, ledger, before);
        var previous = earlier.OrderBy(r => r.ReadAt).TryLast();
        var predicted = previous.Map(p => Points(p) + PointsOf(ledger.Units(p.ReadAt, reading.ReadAt), rateBefore));
        var since = previous.Map(p => ledger.Between(p.ReadAt, reading.ReadAt).ToArray());
        var spent = since.Map(UsageSpend.Of);
        var byModel = since.Map(calls => string.Join(", ", calls.GroupBy(call => call.Model)
            .Select(group => (Model: group.Key, Units: UsageSpend.Of(group).Units))
            .OrderByDescending(pair => pair.Units)
            .Select(pair => $"{pair.Model} {Dollars(pair.Units)}")));
        var parts = new[]
        {
            Inv($"read {Points(reading):0}% at {Clock(reading.ReadAt, zone, "HH:mm:ss")} (resets {Clock(reading.ResetsAt, zone, "HH:mm")}, {reading.Status})"),
            predicted.Map(p => Inv($"reckoned {p:0.0}% (off by {Points(reading) - p:+0.0;-0.0;0.0})")).GetValueOrDefault("first reading of the window"),
            previous.Map(p => Inv($"since {Clock(p.ReadAt, zone, "HH:mm:ss")} ({Points(p):0}%): {Points(reading) - Points(p):+0;-0;0} points")).GetValueOrDefault(""),
            spent.Map(s => $"{Dollars(s.Units)} without reads ({Dollars(s.Dollars)} with), written {Tokens(s.Written)}, output {Tokens(s.Output)}, read {Tokens(s.Read)}, input {Tokens(s.Input)}").GetValueOrDefault(""),
            byModel.Where(text => text.Length > 0).Map(text => $"by model {text}").GetValueOrDefault(""),
            $"rate {Dollars(rateBefore.DollarsPerPoint)} a point ({rateBefore.Source}), now {Dollars(estimate.Rate.DollarsPerPoint)} ({estimate.Rate.Source})",
            estimate.BurnPerHour is { } burn
                ? Inv($"burn {burn:0.0} points/h over {(int)estimate.BusySpan.TotalMinutes} min, {estimate.AverageBusy:0.0} busy, perBusy {(estimate.PerBusy is { } pb ? pb.ToString("0.0", CultureInfo.InvariantCulture) : "none")}")
                : "",
        };
        return "usage reckoning: " + string.Join("; ", parts.Where(part => part.Length > 0));
    }

    // --- helpers -------------------------------------------------------------------------------------------------------

    // A Maybe of a value type as a nullable, for the records that the pipe turns into JSON.
    static T? OrNull<T>(Maybe<T> value) where T : struct => value.HasValue ? value.Value : null;

    // Numbers in words the same on every machine, whatever its decimal separator.
    static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    // A reading in points, rounded to the hundredth so 0.16 reads 16 and not 16.000000000000004 (the event's resolution is
    // one point anyway).
    static double Points(UsageWindow window) => Math.Round(window.Utilization * 100, 2);

    /// <summary>The points an amount of the reckoning's unit makes at a rate.</summary>
    public static double PointsOf(decimal units, ReckoningRate rate) =>
        rate.DollarsPerPoint <= 0m ? 0 : (double)(units / rate.DollarsPerPoint);

    static string Dollars(decimal dollars) => "$" + dollars.ToString("0.00", CultureInfo.InvariantCulture);

    static string Tokens(long tokens) =>
        tokens >= 1_000_000 ? (tokens / 1_000_000d).ToString("0.0", CultureInfo.InvariantCulture) + "M"
        : tokens >= 1_000 ? (tokens / 1_000d).ToString("0", CultureInfo.InvariantCulture) + "K"
        : tokens.ToString(CultureInfo.InvariantCulture);

    static string Clock(DateTimeOffset at, TimeZoneInfo zone, string format) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString(format, CultureInfo.InvariantCulture);

    static string Ago(TimeSpan age) =>
        age < TimeSpan.FromMinutes(1) ? "just now"
        : age < TimeSpan.FromHours(1) ? $"{(int)age.TotalMinutes} min ago"
        : $"{(int)age.TotalHours} h ago";
}
