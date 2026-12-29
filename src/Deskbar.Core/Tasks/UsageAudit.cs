using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE USAGE AUDIT (Deskbar task 1fa9d1fd, docs/superpowers/specs/2026-12-07-usage-audit-design.md). Petre, 2026-11-29:
// "create a button which will audit this whole usage thing". That day the five-hour window jumped four times, and each
// time a session was asked by hand where it went. Each did the same work: read every transcript of the window, weigh
// every call by the cache it wrote, find in the wake ledger which road woke each turn, and name the culprits (cold
// reloads after a reset, the manager's wakes, compactions, deploy checks, wakes that found nothing to do). This is that
// work as code, for any range: the current window, the one before, or two times.
//
// It answers four questions, in this order in the markdown:
//   1. What used the range, in meter points, by cause and by task.
//   2. What Deskbar's own automation spent against the user's own work.
//   3. What was avoidable: cold reloads keep-warm should have caught, large reloads not compacted first, wakes that
//      found nothing to do. Suspects, not verdicts: each names its time, task and size, and a person (or the explainer)
//      judges.
//   4. Whether keep-warm, compaction and the pace did their job.
//
// PURE: calls, sessions and the usage log in, a report record and markdown out. The App reads the transcripts (the
// usage investigator's reader), names each call's cause from the wake ledger (UsageDigest.CallsOf) and hands it all
// here; UsageAudits (UsageAudits.cs) picks the range and keeps the records.
//
// POINTS ARE DOLLARS WITHOUT CACHE READS, over a rate in dollars a point: the reckoning's unit (UsageReckoning's header has
// the measurement; the meter barely moves on reads) and the one the alarm and the digest count in. Until report #201 the
// audit counted cache-write tokens, 9.7 points a million, and one spend had two prices. Against IT-PC094's meter over the
// windows of 2026-12-12 to 12-25 it had mostly to itself, dollars did slightly better (R² 0.55 against 0.49).
// The meter's own rise over the range (from the usage log's readings) is shown beside the sum, and a gap ABOVE the sum is
// named "from elsewhere" rather than scaled away: scaling it up would hide that another computer or claude.ai spent from
// the same window.
//
// THE RATE (RateOf). An investigation's audit counts at its trip's rate (AuditInput.Rate), so both comments, the alarm and
// the title agree. Any other audit takes the default, and scales it when the transcripts explain more than the meter rose
// (72.6 against 16.0 in report #159): nothing else can have spent the difference, so a point simply costs more in that
// window. Every row counts at the scaled rate, and the markdown names both figures.
//
// CAUSES. A call's cause is the wake ledger's road for its turn (UsageDigest.CallsOf; "typed" when nothing of Deskbar's
// woke it). Three corrections, because the ledger cannot know them:
//   * Keep-warm pings and the compaction Deskbar runs before a resume have no wake reason of their own, so their turns
//     read as "typed", the user's. The usage log records both, by task and minute (UsageEventKind.KeepWarm, Compact):
//     a call of that task's sessions next to one of those events, "typed" or not (see Counted), takes the event's cause instead. The digest
//     names the pings by the same rule (WithKeepWarm, report #211).
//   * A call before the ledger's first entry (it began on 2026-11-30) is "unknown", never "typed": the honest answer
//     for a day the ledger did not see, and kept apart from both sides.

/// <summary>A session that made calls in the audit's range: its id, what it is ("a7604100 \"Title\"", "manager"), the task it works on, and its transcript.</summary>
public sealed record AuditSession(string SessionId, string Label, Maybe<Guid> TaskId, string Transcript);

/// <summary>
/// Everything an audit is made of. <paramref name="From"/> to <paramref name="To"/> is the range; <paramref name="WholeWindow"/>
/// says it is one five-hour window from its start, so the meter's rise is its last reading (a window starts at 0).
/// <paramref name="Calls"/> are every session's calls with their ledger cause, as UsageDigest.CallsOf names them;
/// <paramref name="Events"/> the usage log's lines around the range (readings, keep-warm, compactions);
/// <paramref name="LedgerFrom"/> the wake ledger's first entry, before which a "typed" call is "unknown";
/// <paramref name="Boundaries"/> every compaction the sessions' transcripts record (ClaudeUsage.CompactionsOf), with its session;
/// <paramref name="Rate"/> the rate to count at, an investigation's trip's own; none works it out (UsageAudit.RateOf).
/// </summary>
public sealed record AuditInput(
    DateTimeOffset From,
    DateTimeOffset To,
    bool WholeWindow,
    IReadOnlyList<AuditSession> Sessions,
    IReadOnlyList<DigestCall> Calls,
    IReadOnlyList<UsageEvent> Events,
    Maybe<DateTimeOffset> LedgerFrom,
    IReadOnlyList<(string SessionId, CompactBoundary Boundary)>? Boundaries = null,
    ReckoningRate? Rate = null);

/// <summary>Which side of the line a cause falls on: Deskbar's own automation, the user's own work, or not known.</summary>
public enum AuditSide { Deskbar, Yours, Unknown }

/// <summary>One call as the audit counts it: its session, the call, the cause after the corrections, its wake's time, and its points.</summary>
public sealed record AuditCall(string SessionId, UsageCall Call, string Cause, Maybe<DateTimeOffset> WokenAt, double Points,
    bool FollowUp = false);

/// <summary>One row by cause: its side, how many sessions and calls, its points and its share of the range's points.</summary>
public sealed record AuditCauseRow(string Cause, AuditSide Side, int Sessions, int Calls, double Points, double Share);

/// <summary>One row by task (or session with no task): the cause it spent most under, its calls, cold reloads, compactions, and points.</summary>
public sealed record AuditTaskRow(string Label, string Cause, int Calls, int Reloads, int Compactions, double Points);

/// <summary>Why a suspect is on the avoidable list.</summary>
public enum AuditSuspect
{
    /// <summary>A cold reload in a session keep-warm pinged within the hour before: the ping was meant to keep that cache.</summary>
    KeepWarmMissed,
    /// <summary>A cold reload of a large context on a wake of Deskbar's with no compaction before it.</summary>
    NotCompacted,
    /// <summary>A wake of Deskbar's that made a few calls and cost a point or more: it reloaded and found nothing to do.</summary>
    NothingToDo,
}

/// <summary>One avoidable suspect: what kind, when, which session and task, its cause, how much it wrote, how many calls and points.</summary>
public sealed record AuditAvoidable(AuditSuspect Kind, DateTimeOffset At, string SessionId, string Label, string Cause, long Written, int Calls, double Points);

/// <summary>Keep-warm in the range: pings sent, the tasks they went to, what they cost (as the log measured), and how many missed the cache.</summary>
public sealed record AuditKeepWarm(int Pings, int Tasks, double Points, int Missed);

/// <summary>
/// Compaction before a resume in the range: how many, the points of the resumes' first calls, the tokens before and after, and the points the
/// smaller reloads saved. <paramref name="Unlogged"/> counts the compactions only the transcripts record,
/// <paramref name="Automatic"/> how many of those Claude Code ran by itself, and <paramref name="UnloggedBefore"/> their
/// context before. <paramref name="Own"/> is what compacting itself cost, whoever asked for it.
/// </summary>
public sealed record AuditCompaction(int Count, double Points, long Before, long After, double Saved, int Unlogged = 0, int Automatic = 0, long UnloggedBefore = 0,
    AuditOwnCalls? Own = null);

/// <summary>
/// The compactions' own calls in the range (UsageCall.Compaction): how many, their points, the tokens they wrote and read,
/// and <paramref name="Input"/>, what they sent as plain input.
/// </summary>
public sealed record AuditOwnCalls(int Count, double Points, long Written, long Read, long Input);

/// <summary>The pace: when the meter first read <see cref="UsageAudit.ReserveLine"/> or more, and what each side spent after it.</summary>
public sealed record AuditPace(Maybe<DateTimeOffset> CrossedAt, double DeskbarPast, double YoursPast, double UnknownPast);

/// <summary>A whole audit: the range, the calls as counted, the meter's rise, and every table.</summary>
public sealed record AuditReport(
    DateTimeOffset From,
    DateTimeOffset To,
    IReadOnlyList<AuditCall> Calls,
    double Explained,
    Maybe<double> MeterRose,
    Maybe<int> LastReading,
    IReadOnlyList<AuditCauseRow> ByCause,
    IReadOnlyList<AuditTaskRow> ByTask,
    IReadOnlyList<AuditAvoidable> Avoidable,
    AuditKeepWarm KeepWarm,
    AuditCompaction Compaction,
    AuditPace Pace,
    ReckoningRate Rate,
    double AtDefault)
{
    // Rate: what every row counts at (UsageAudit.RateOf). AtDefault: what the calls come to at the default rate, shown
    // beside the meter when the rate was scaled to it.
    /// <summary>The points one side spent in the range.</summary>
    public double PointsOf(AuditSide side) => ByCause.Where(r => r.Side == side).Sum(r => r.Points);
}

public static class UsageAudit
{
    /// <summary>The source of a rate RateOf scaled to the range's meter readings.</summary>
    public const string Scaled = "scaled to the meter over this range";

    /// <summary>The cause of a keep-warm ping's turn (the usage log's keep-warm events; the ledger has no reason for it).</summary>
    public const string KeepWarm = "keep-warm";

    /// <summary>The cause of the compaction Deskbar runs before a resume (the usage log's compact events).</summary>
    public const string Compaction = "compaction";

    /// <summary>The cause of a call before the wake ledger began: neither side can be told.</summary>
    public const string Unknown = "unknown";

    /// <summary>The label of the manager's session (UsageInvestigationActions.Labels); keep-warm and compaction events with no task are its.</summary>
    public const string ManagerLabel = "manager";

    /// <summary>A keep-warm ping's turn: calls from this long before its event (the event is written as the ping goes)...</summary>
    public static readonly TimeSpan KeepWarmBefore = TimeSpan.FromSeconds(15);

    /// <summary>...to this long after it (the reply is read and costed within seconds).</summary>
    public static readonly TimeSpan KeepWarmAfter = TimeSpan.FromMinutes(2);

    /// <summary>The compaction's calls: from this long before its event (written once the compaction ends) up to it.</summary>
    public static readonly TimeSpan CompactionBefore = TimeSpan.FromMinutes(5);

    /// <summary>A cold reload in a session keep-warm pinged within this long before was meant to be caught.</summary>
    public static readonly TimeSpan KeepWarmCovers = TimeSpan.FromHours(1);

    /// <summary>A cold reload of this many tokens or more, on a wake of Deskbar's, should have been compacted first (task dc345fc4).</summary>
    public const long CompactFrom = 150_000;

    /// <summary>A compaction this long before a reload counts as the reload's own.</summary>
    public static readonly TimeSpan CompactedWithin = TimeSpan.FromMinutes(5);

    /// <summary>The reserve's normal line: the pace verdict says what each side spent past it.</summary>
    public const int ReserveLine = 85;

    /// <summary>The rows the cause and task tables keep before folding the rest into one "others" row.</summary>
    public const int TableRows = 10;

    /// <summary>The avoidable suspects listed per kind; the rest are counted.</summary>
    public const int SuspectsListed = 5;

    /// <summary>
    /// The causes on the user's side: UsageDigest.UsersOwn (typed, the user's start, comment, open and manager message)
    /// and the manager's relay of the user's own words (WakeReason.ManagerRelay), which the reserve stop also counts as the
    /// user's own.
    /// </summary>
    public static readonly IReadOnlySet<string> Yours =
        new HashSet<string>(UsageDigest.UsersOwn.Append("manager-relay"), StringComparer.Ordinal);

    /// <summary>
    /// The rate the range is counted at (THE RATE in the header): the input's own when it has one, else the default, raised
    /// to the meter when the range's calls at the default explain more than the meter rose. Never lowered: a meter
    /// above the sum may be another computer's spend. Only calls up to the range's last reading are set against the rise
    /// (the meter has not seen the later ones yet, and an investigation runs right after a burst, review of the branch),
    /// and a rise under <see cref="ScaleFrom"/> points leaves the default alone: readings are whole percents, too coarse to
    /// scale by when the rise is small.
    /// </summary>
    public static ReckoningRate RateOf(AuditInput input)
    {
        if (input.Rate is { } given) return given;
        var readings = Readings(input);
        if (readings.Count == 0) return UsageReckoning.Default;
        var units = UsageSpend.Of(InRange(input).Where(c => c.Call.At <= readings[^1].At).Select(c => c.Call)).Units;
        return MeterRose(input)
            .Where(rose => rose >= ScaleFrom && UsageReckoning.PointsOf(units, UsageReckoning.Default) > rose)
            .Map(rose => new ReckoningRate(units / (decimal)rose, Scaled))
            .GetValueOrDefault(UsageReckoning.Default);
    }

    /// <summary>The smallest meter rise RateOf scales the rate to (a whole-percent reading is up to a point off).</summary>
    public const double ScaleFrom = 5;

    // The input's calls inside its range.
    static IEnumerable<DigestCall> InRange(AuditInput input) => input.Calls.Where(c => c.Call.At >= input.From && c.Call.At <= input.To);

    /// <summary>The side a cause falls on.</summary>
    public static AuditSide SideOf(string cause) =>
        cause == Unknown ? AuditSide.Unknown : Yours.Contains(cause) ? AuditSide.Yours : AuditSide.Deskbar;

    // THE USAGE LOG'S WORDS. The log keeps sentences (UsageEvents), so the numbers are read back from them. A line a later
    // build words differently is skipped, never fatal: the audit then misses one number, and says nothing wrong.
    static readonly Regex ReadingWords = new(@"^Read (\d+)% of the five-hour window", RegexOptions.CultureInvariant);
    static readonly Regex KeepWarmCostWords = new(@"^Keep-warm ping to .* cost ([0-9.]+) points", RegexOptions.CultureInvariant);
    static readonly Regex CompactedWords = new(@"(\d+) to (\d+) tokens", RegexOptions.CultureInvariant);

    /// <summary>The five-hour percent a reading's line holds; none for any other line.</summary>
    public static Maybe<int> ReadingOf(UsageEvent entry) =>
        entry.Kind == UsageEventKind.Reading && ReadingWords.Match(entry.Text) is { Success: true } m
            ? Maybe.From(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            : Maybe<int>.None;

    // A keep-warm line is either the ping as it goes (UsageEvents.KeepWarmSent) or its cost once read (KeepWarmCost).
    static bool IsPing(UsageEvent e) => e.Kind == UsageEventKind.KeepWarm && e.Text.Contains(", its cache would go cold", StringComparison.Ordinal);

    static Maybe<double> PingCost(UsageEvent e) =>
        e.Kind == UsageEventKind.KeepWarm && KeepWarmCostWords.Match(e.Text) is { Success: true } m
        && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var points)
            ? Maybe.From(points)
            : Maybe<double>.None;

    static Maybe<(long Before, long After)> Compacted(UsageEvent e) =>
        e.Kind == UsageEventKind.Compact && CompactedWords.Match(e.Text) is { Success: true } m
            ? Maybe.From((long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)))
            : Maybe<(long, long)>.None;

    // Whether a usage-log event (by its task, or none for the manager) is about this session.
    static bool About(UsageEvent e, AuditSession session) =>
        e.TaskId.HasValue
            ? session.TaskId.HasValue && session.TaskId.Value == e.TaskId.Value
            : session.TaskId.HasNoValue && session.Label == ManagerLabel;

    // Whether a call falls from `before` ahead of one of these events to `after` past it, in the session the event is about.
    static bool Near(DigestCall call, AuditSession? session, IReadOnlyList<UsageEvent> events, TimeSpan before, TimeSpan after) =>
        session is not null && events.Any(e => About(e, session) && call.Call.At >= e.At - before && call.Call.At <= e.At + after);

    /// <summary>
    /// The calls with those of Deskbar's keep-warm pings given the cause "keep-warm", by the usage log's time WHATEVER the
    /// ledger said (see Counted). The audit and the digest both name pings here, so one call never reads "keep-warm" in
    /// one comment and "typed" in the other (report #211). A compaction's own call is never a ping's.
    /// </summary>
    public static IReadOnlyList<DigestCall> WithKeepWarm(IEnumerable<DigestCall> calls, IReadOnlyList<AuditSession> sessions,
        IReadOnlyList<UsageEvent> events)
    {
        var byId = sessions.ToDictionary(s => s.SessionId, StringComparer.OrdinalIgnoreCase);
        var pings = events.Where(e => e.Kind == UsageEventKind.KeepWarm).ToList();
        return calls
            .Select(c => !c.Call.Compaction && Near(c, byId.GetValueOrDefault(c.SessionId), pings, KeepWarmBefore, KeepWarmAfter)
                ? c with { Cause = KeepWarm }
                : c)
            .ToList();
    }

    /// <summary>
    /// The range's calls with their causes corrected (see CAUSES in the header) and their points. A "typed" call of a
    /// session keep-warm pinged around that moment is "keep-warm"; one in the minutes before a compaction of its task is
    /// "compaction"; one before the ledger began is "unknown".
    /// </summary>
    public static IReadOnlyList<AuditCall> Counted(AuditInput input) => Counted(input, RateOf(input));

    /// <summary>The same, each call's points at <paramref name="rate"/> (RateOf).</summary>
    public static IReadOnlyList<AuditCall> Counted(AuditInput input, ReckoningRate rate)
    {
        var sessions = input.Sessions.ToDictionary(s => s.SessionId, StringComparer.OrdinalIgnoreCase);
        var compactions = input.Events.Where(e => e.Kind == UsageEventKind.Compact).ToList();
        return WithKeepWarm(InRange(input), input.Sessions, input.Events)
            .OrderBy(c => c.Call.At)
            .Select(c =>
            {
                // Keep-warm and compaction go by the usage log's time, WHATEVER the ledger said: a compaction is recorded
                // under the wake that asked for it (ClaudeSessions.RunCompaction: "stall-ask", "reserve-resume"), and a
                // ping's turn can fold into the turn before it, so neither reliably reads as "typed". Both only ever reach an
                // idle session, so the calls in those few minutes are theirs (measured on the 12-01 evening: with the
                // "typed"-only rule both lines read 0.0 points beside 51 pings and 28 compactions).
                // A compaction's own call is never a ping's. One Claude Code ran by itself keeps the cause of the turn it ran in.
                var cause = c.Cause == KeepWarm ? KeepWarm
                    : Near(c, sessions.GetValueOrDefault(c.SessionId), compactions, CompactionBefore, TimeSpan.Zero) ? Compaction
                    : c.Cause != WakeLedger.Typed ? c.Cause
                    : input.LedgerFrom.Map(start => c.Call.At < start).GetValueOrDefault(true) ? Unknown
                    : c.Cause;
                return new AuditCall(c.SessionId, c.Call, cause, c.WokenAt, UsageReckoning.PointsOf([c.Call], rate), c.FollowUp);
            })
            .ToList();
    }

    /// <summary>
    /// How far the meter rose over the range, from the usage log's readings; none without a reading in it. One whole window
    /// rose by its last reading. Any other range rises by each stretch between resets (a reading lower than the one before
    /// it): the first stretch from its first reading, every later one from 0, since a window starts empty.
    /// </summary>
    public static Maybe<double> MeterRose(AuditInput input)
    {
        var inside = Readings(input);
        if (inside.Count == 0) return Maybe<double>.None;
        if (input.WholeWindow) return Maybe.From((double)inside[^1].Percent);
        // Readings are only logged when the figure moves (UsageLog.ReadingMoved), so the range's first one can be well after
        // its start: the last reading before the range is where its first stretch starts (review of the branch). A reset
        // between them shows as a drop, which the split below turns into a stretch from 0, so an old window adds nothing.
        var before = input.Events.Where(e => e.At < input.From)
            .Select(e => (e.At, Percent: ReadingOf(e)))
            .Where(r => r.Percent.HasValue)
            .OrderBy(r => r.At)
            .Select(r => (r.At, r.Percent.Value))
            .TryLast();
        var readings = before.Match(b => (IReadOnlyList<(DateTimeOffset At, int Percent)>)[b, .. inside], () => inside);
        var stretches = readings.Skip(1).Aggregate(
            new List<List<int>> { new() { readings[0].Percent } },
            (all, r) =>
            {
                if (r.Percent < all[^1][^1]) all.Add([0, r.Percent]);
                else all[^1].Add(r.Percent);
                return all;
            });
        return Maybe.From(stretches.Sum(s => (double)(s[^1] - s[0])));
    }

    // The range's readings, oldest first.
    static IReadOnlyList<(DateTimeOffset At, int Percent)> Readings(AuditInput input) =>
        input.Events.Where(e => e.At >= input.From && e.At <= input.To)
            .Select(e => (e.At, Percent: ReadingOf(e)))
            .Where(r => r.Percent.HasValue)
            .Select(r => (r.At, r.Percent.Value))
            .OrderBy(r => r.At)
            .ToList();

    /// <summary>The range's points by cause, the largest first.</summary>
    public static IReadOnlyList<AuditCauseRow> ByCause(IReadOnlyList<AuditCall> calls)
    {
        var total = calls.Sum(c => c.Points);
        return calls.GroupBy(c => c.Cause, StringComparer.Ordinal)
            .Select(g => new AuditCauseRow(g.Key, SideOf(g.Key), g.Select(c => c.SessionId).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                g.Count(), g.Sum(c => c.Points), total == 0 ? 0 : g.Sum(c => c.Points) / total))
            .OrderByDescending(r => r.Points).ThenBy(r => r.Cause, StringComparer.Ordinal)
            .ToList();
    }

    // A call of a compaction: its own, or one next to a compaction the usage log has.
    static bool Compacting(AuditCall call) => call.Call.Compaction || call.Cause == Compaction;

    /// <summary>
    /// The range's points by task: a task's sessions together under its label, a session with no task under its own. Each
    /// row counts its cold reloads (calls writing UsageDigest.ReloadTokens or more, the compactions' own calls left out)
    /// and its compactions: the usage log's (Deskbar's, before a resume) and the ones only the transcripts have (UnloggedCompactions). The largest first.
    /// </summary>
    public static IReadOnlyList<AuditTaskRow> ByTask(AuditInput input, IReadOnlyList<AuditCall> calls)
    {
        var sessions = input.Sessions.ToDictionary(s => s.SessionId, StringComparer.OrdinalIgnoreCase);
        var compactions = input.Events.Where(e => e.Kind == UsageEventKind.Compact && e.At >= input.From && e.At <= input.To).ToList();
        var unlogged = UnloggedCompactions(input);
        return calls
            .GroupBy(c => sessions.GetValueOrDefault(c.SessionId) is { } s ? s.TaskId.Map(id => id.ToString()).GetValueOrDefault(s.Label) : c.SessionId,
                StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var own = g.Select(c => sessions.GetValueOrDefault(c.SessionId)).OfType<AuditSession>().ToList();
                var label = own.Count > 0 ? own[0].Label : Short(g.First().SessionId);
                var main = g.GroupBy(c => c.Cause, StringComparer.Ordinal).OrderByDescending(byCause => byCause.Sum(c => c.Points)).First().Key;
                var reloads = g.Count(c => c.Call.Written >= UsageDigest.ReloadTokens && !Compacting(c));
                var ids = g.Select(c => c.SessionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var compacted = (own.Count > 0 ? compactions.Count(e => About(e, own[0])) : 0)
                    + unlogged.Count(c => ids.Contains(c.SessionId));
                return new AuditTaskRow(label, main, g.Count(), reloads, compacted, g.Sum(c => c.Points));
            })
            .OrderByDescending(r => r.Points).ThenBy(r => r.Label, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// The avoidable suspects (see the header's third question), the costliest first within each kind. A cold reload is a
    /// call writing UsageDigest.ReloadTokens or more that is not itself a compaction's; it is "keep-warm missed" when its
    /// session had a keep-warm ping within KeepWarmCovers before it, else "not compacted" when it wrote CompactFrom or more
    /// on a wake of Deskbar's with no compaction of its task within CompactedWithin before it. "Nothing to do" is the
    /// digest's empty wake, decided by the same rule (UsageDigest.IsEmpty, report #159): a wake of Deskbar's that made
    /// UsageDigest.EmptyWakeCalls calls or fewer, cost a point or more, had no turn-end follow-up, and is not still working
    /// at the range's end.
    /// </summary>
    public static IReadOnlyList<AuditAvoidable> Avoidable(AuditInput input, IReadOnlyList<AuditCall> calls)
    {
        var sessions = input.Sessions.ToDictionary(s => s.SessionId, StringComparer.OrdinalIgnoreCase);
        string Label(string id) => sessions.GetValueOrDefault(id)?.Label ?? Short(id);
        bool Before(UsageEventKind kind, Func<UsageEvent, bool> which, AuditCall c, TimeSpan within) =>
            sessions.GetValueOrDefault(c.SessionId) is { } s
            && input.Events.Any(e => e.Kind == kind && which(e) && About(e, s) && e.At <= c.Call.At && c.Call.At - e.At <= within);

        var reloads = calls.Where(c => c.Call.Written >= UsageDigest.ReloadTokens && !Compacting(c) && c.Cause != KeepWarm).ToList();
        var missed = reloads.Where(c => Before(UsageEventKind.KeepWarm, IsPing, c, KeepWarmCovers)).ToList();
        var notCompacted = reloads.Except(missed)
            .Where(c => c.Call.Written >= CompactFrom && SideOf(c.Cause) == AuditSide.Deskbar
                && !Before(UsageEventKind.Compact, _ => true, c, CompactedWithin))
            .ToList();
        // A reload already listed is not listed again inside a "nothing to do" wake, so the headline total counts each
        // call once (review of the branch: a cold 200K stall ask that only asked was in both lists).
        var listed = missed.Concat(notCompacted).ToHashSet();
        var empty = calls
            // A compaction or a keep-warm ping is its own line, never a wake that found nothing to do, even when the
            // ledger grouped it under a wake (a compaction carries the wake that asked for it, ClaudeSessions.RunCompaction).
            .Where(c => c.WokenAt.HasValue && SideOf(c.Cause) == AuditSide.Deskbar && !Compacting(c) && c.Cause != KeepWarm)
            .GroupBy(c => (Session: c.SessionId.ToLowerInvariant(), WokenAt: c.WokenAt.Value))
            .Select(g => g.ToList())
            .Where(w => !w.Any(listed.Contains))
            .Where(w => UsageDigest.IsEmpty(w.Count, w.Sum(c => c.Points), w.Count(c => c.FollowUp), w.Max(c => c.Call.At), input.To))
            .Select(w => new AuditAvoidable(AuditSuspect.NothingToDo, w[0].WokenAt.Value, w[0].SessionId, Label(w[0].SessionId), w[0].Cause,
                w.Sum(c => c.Call.Written), w.Count, w.Sum(c => c.Points)));
        AuditAvoidable Reload(AuditSuspect kind, AuditCall c) =>
            new(kind, c.Call.At, c.SessionId, Label(c.SessionId), c.Cause, c.Call.Written, 1, c.Points);
        return missed.Select(c => Reload(AuditSuspect.KeepWarmMissed, c))
            .Concat(notCompacted.Select(c => Reload(AuditSuspect.NotCompacted, c)))
            .Concat(empty)
            .OrderBy(a => a.Kind).ThenByDescending(a => a.Points)
            .ToList();
    }

    /// <summary>
    /// Keep-warm in the range: pings sent and tasks pinged (the usage log's lines), their cost, and the misses. The cost is
    /// the pings' own calls (Counted names them "keep-warm"), at the same rate as every other row, so the line and
    /// the cause table agree; the log's own "cost N points" lines (KeepWarm.Points' estimate) stand in only when no ping's call is in the transcripts.
    /// Measured on 12-01: a ping writes a few hundred to a few thousand tokens, so 51 pings came to a few hundredths.
    /// </summary>
    public static AuditKeepWarm KeepWarmOf(AuditInput input, IReadOnlyList<AuditCall> calls)
    {
        var lines = input.Events.Where(e => e.Kind == UsageEventKind.KeepWarm && e.At >= input.From && e.At <= input.To).ToList();
        var pings = lines.Where(IsPing).ToList();
        var own = calls.Where(c => c.Cause == KeepWarm).ToList();
        return new AuditKeepWarm(pings.Count, pings.Select(e => e.TaskId).Distinct().Count(),
            own.Count > 0 ? own.Sum(c => c.Points) : lines.Select(PingCost).Where(p => p.HasValue).Sum(p => p.Value),
            lines.Count(e => e.Text.Contains("MISSED", StringComparison.Ordinal)));
    }

    /// <summary>
    /// The range's compactions that have no line in the usage log. The log only has those Deskbar runs before a resume, so the
    /// audit said 0 with an automatic one in the range (Deskbar-reports #188), while the transcripts have them all: Claude
    /// Code's automatic ones, a typed /compact, and those of Deskbar's Compact buttons and of the manager going cold, which
    /// run the same command and log nothing. A boundary up to CompactionBefore ahead of one of the log's lines is that line's
    /// own when the line is about its session or names the same size before; the size matches a session that has left its
    /// task since. The line is written once the compaction ends, so the boundary comes first (measured: 3 to 4 seconds).
    /// </summary>
    public static IReadOnlyList<(string SessionId, CompactBoundary Boundary)> UnloggedCompactions(AuditInput input)
    {
        var sessions = input.Sessions.ToDictionary(s => s.SessionId, StringComparer.OrdinalIgnoreCase);
        var logged = input.Events.Where(e => e.Kind == UsageEventKind.Compact).ToList();
        return (input.Boundaries ?? [])
            .Where(b => b.Boundary.At >= input.From && b.Boundary.At <= input.To)
            // A fork's transcript repeats its parent's lines.
            .DistinctBy(b => b.Boundary.Key)
            .Where(b => !logged.Any(e => b.Boundary.At <= e.At && e.At - b.Boundary.At <= CompactionBefore
                && ((sessions.TryGetValue(b.SessionId, out var session) && About(e, session))
                    || Compacted(e).Map(sizes => sizes.Before == b.Boundary.Before).GetValueOrDefault(false))))
            .ToList();
    }

    /// <summary>How soon after a compaction's line the resume's first call comes (measured on 12-01: 5 to 10 seconds).</summary>
    public static readonly TimeSpan ResumeAfterCompaction = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Compaction before a resume in the range: how many (the usage log's), what the resumes wrote straight after them,
    /// the context before and after, and what the smaller reload saved: the tokens a compaction took out are tokens the
    /// resume did not write. The resume's first call, a few seconds after the line, writes the compacted context again (45K
    /// to 55K on 12-01): the price of the compacted resume, counted under its wake. The compactions' own calls are apart
    /// (AuditOwnCalls), Claude Code's automatic ones included; ClaudeUsage's header says where they are written and what
    /// they cost. They are of the calls in the range, not of its compactions: an automatic one is prepared
    /// ahead, and a subagent's is among them while its boundary is not counted (ClaudeUsage.CompactionsOf).
    /// </summary>
    public static AuditCompaction CompactionOf(AuditInput input, IReadOnlyList<AuditCall> calls, ReckoningRate rate)
    {
        var sessions = input.Sessions.ToDictionary(s => s.SessionId, StringComparer.OrdinalIgnoreCase);
        var events = input.Events.Where(e => e.Kind == UsageEventKind.Compact && e.At >= input.From && e.At <= input.To).ToList();
        var known = events.Select(Compacted).Where(s => s.HasValue).Select(s => s.Value).ToList();
        var before = known.Sum(s => s.Before);
        var after = known.Sum(s => s.After);
        // Each compaction's resume: the first call of its task's sessions within ResumeAfterCompaction after the line.
        var resumes = events.Select(e => (Sizes: Compacted(e), First: calls
                .Where(c => !c.Call.Compaction && c.Call.At >= e.At && c.Call.At <= e.At + ResumeAfterCompaction
                    && sessions.TryGetValue(c.SessionId, out var session) && About(e, session))
                .OrderBy(c => c.Call.At)
                .TryFirst()))
            .ToList();
        var resumed = resumes.Sum(r => r.First.Map(first => first.Points).GetValueOrDefault(0));
        // The tokens a compaction took out, at the hour-cache write price of the model that resumed (an unknown one is
        // priced as the current Opus, ClaudePrices.RateOf).
        var saved = resumes.Sum(r => r.Sizes.Map(sizes => ReloadSpread.Points(Math.Max(0, sizes.Before - sizes.After),
            r.First.Map(first => first.Call.Model).GetValueOrDefault(""), ResumeCompaction.HourCache, rate)).GetValueOrDefault(0));
        var unlogged = UnloggedCompactions(input);
        var own = calls.Where(c => c.Call.Compaction).ToList();
        return new AuditCompaction(events.Count, resumed, before, after,
            saved, unlogged.Count, unlogged.Count(c => c.Boundary.Automatic),
            unlogged.Sum(c => c.Boundary.Before),
            new AuditOwnCalls(own.Count, own.Sum(c => c.Points), own.Sum(c => c.Call.Written), own.Sum(c => c.Call.Read), own.Sum(c => c.Call.Input)));
    }

    /// <summary>When the meter first read ReserveLine or more in the range, and what each side spent from then on.</summary>
    public static AuditPace PaceOf(AuditInput input, IReadOnlyList<AuditCall> calls)
    {
        var crossed = Readings(input).TryFirst(r => r.Percent >= ReserveLine).Map(r => r.At);
        double Past(AuditSide side) => crossed.Map(at => calls.Where(c => c.Call.At >= at && SideOf(c.Cause) == side).Sum(c => c.Points)).GetValueOrDefault(0);
        return new AuditPace(crossed, Past(AuditSide.Deskbar), Past(AuditSide.Yours), Past(AuditSide.Unknown));
    }

    /// <summary>The whole audit of an input.</summary>
    public static AuditReport Build(AuditInput input)
    {
        var rate = RateOf(input);
        var calls = Counted(input, rate);
        var readings = Readings(input);
        return new AuditReport(input.From, input.To, calls, calls.Sum(c => c.Points), MeterRose(input),
            readings.Count > 0 ? Maybe.From(readings[^1].Percent) : Maybe<int>.None,
            ByCause(calls), ByTask(input, calls), Avoidable(input, calls), KeepWarmOf(input, calls), CompactionOf(input, calls, rate),
            PaceOf(input, calls), rate, UsageReckoning.PointsOf(calls.Select(c => c.Call), UsageReckoning.Default));
    }

    /// <summary>
    /// The audit as markdown, the line Deskbar writes on the audit's task (and the second line on an investigation's):
    /// the range and how points are counted, the sides, the causes, the tasks, the avoidable list, then a line each on
    /// keep-warm, compaction and the pace. Times in <paramref name="zone"/>; <paramref name="title"/> opens it.
    /// </summary>
    public static string Markdown(AuditReport report, string title, TimeZoneInfo zone)
    {
        string Time(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
        string P(double points) => points.ToString("0.0", CultureInfo.InvariantCulture);
        string Pct(double share) => (share * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
        var total = report.Explained;
        var text = new StringBuilder();

        text.AppendLine(title + report.LastReading.Match(r => $" (last read {r}%).", () => "."));
        var counted = $"Points are dollars at API prices without cache reads, at {UsageReckoning.Words(report.Rate)}. ";
        // Scaled (RateOf): say so, with the default's own figure, the one number that says a point cost more here.
        text.AppendLine(report.Rate.Source == Scaled
            ? counted + $"The default {UsageReckoning.Default.DollarsPerPoint.ToString("$0.00", CultureInfo.InvariantCulture)} would explain "
              + $"{P(report.AtDefault)} here against a meter rise of {P(report.MeterRose.GetValueOrDefault(total))}. Transcripts on this machine explain {P(total)}."
            : counted
            + report.MeterRose.Match(
                rose => rose - total is var gap && Math.Abs(gap) < 0.5
                    ? $"Transcripts on this machine explain {P(total)}; the meter rose {P(rose)}."
                    : gap > 0
                        ? $"Transcripts on this machine explain {P(total)}; the meter rose {P(rose)}, so {P(gap)} came from elsewhere (another computer, claude.ai, or the rate's error)."
                        : $"Transcripts on this machine explain {P(total)}; the meter rose only {P(rose)}, so this rate runs {P(-gap)} high here.",
                () => $"Transcripts on this machine explain {P(total)}; the usage log has no reading in this range to check it against."));
        text.AppendLine();
        if (report.Calls.Count == 0)
        {
            text.Append("No calls on this machine in this range.");
            return text.ToString();
        }

        // 2. The sides, then 1. the causes and the tasks.
        text.AppendLine("| Who | Points | Share |");
        text.AppendLine("|---|--:|--:|");
        new[] { (AuditSide.Deskbar, "Deskbar's own"), (AuditSide.Yours, "Yours"), (AuditSide.Unknown, "Unknown (before the wake ledger)") }
            // Named elements: an inferred "Item2" would be the tuple's second slot, the points, not the words.
            .Select(side => (Side: side.Item1, Words: side.Item2, Points: report.PointsOf(side.Item1)))
            // The unknown row only shows when something was spent before the wake ledger began.
            .Where(side => side.Points > 0 || side.Side != AuditSide.Unknown)
            .ToList()
            .ForEach(side => text.AppendLine($"| {side.Words} | {P(side.Points)} | {Pct(total == 0 ? 0 : side.Points / total)} |"));
        text.AppendLine();

        text.AppendLine("| Cause | Side | Sessions | Calls | Points | Share |");
        text.AppendLine("|---|---|--:|--:|--:|--:|");
        report.ByCause.Take(TableRows).ToList().ForEach(r =>
            text.AppendLine($"| {r.Cause} | {SideWord(r.Side)} | {r.Sessions} | {r.Calls} | {P(r.Points)} | {Pct(r.Share)} |"));
        if (report.ByCause.Count > TableRows)
        {
            var rest = report.ByCause.Skip(TableRows).ToList();
            text.AppendLine($"| {rest.Count} others | | | {rest.Sum(r => r.Calls)} | {P(rest.Sum(r => r.Points))} | {Pct(rest.Sum(r => r.Share))} |");
        }
        text.AppendLine();

        text.AppendLine("| Task | Spent most on | Calls | Cold reloads | Compactions | Points |");
        text.AppendLine("|---|---|--:|--:|--:|--:|");
        report.ByTask.Take(TableRows).ToList().ForEach(r =>
            text.AppendLine($"| {Cell(r.Label)} | {r.Cause} | {r.Calls} | {r.Reloads} | {r.Compactions} | {P(r.Points)} |"));
        if (report.ByTask.Count > TableRows)
        {
            var rest = report.ByTask.Skip(TableRows).ToList();
            text.AppendLine($"| {rest.Count} others | | {rest.Sum(r => r.Calls)} | {rest.Sum(r => r.Reloads)} | {rest.Sum(r => r.Compactions)} | {P(rest.Sum(r => r.Points))} |");
        }
        text.AppendLine();

        // 3. The avoidable list.
        var avoidable = report.Avoidable;
        text.AppendLine(avoidable.Count == 0
            ? "Avoidable: nothing stands out."
            : $"Avoidable, {P(avoidable.Sum(a => a.Points))} points:");
        avoidable.GroupBy(a => a.Kind).ToList().ForEach(kind =>
        {
            var all = kind.ToList();
            text.AppendLine($"- {all.Count} {SuspectWords(kind.Key, all.Count)}, {P(all.Sum(a => a.Points))} points"
                + (all.Count > SuspectsListed ? $" (the {SuspectsListed} largest):" : ":"));
            all.Take(SuspectsListed).ToList().ForEach(a => text.AppendLine(kind.Key == AuditSuspect.NothingToDo
                ? $"  - {Time(a.At)} {a.Cause} woke {Cell(a.Label)}: {a.Calls} calls, {Tokens(a.Written)} written, {P(a.Points)} points"
                : $"  - {Time(a.At)} {Cell(a.Label)} ({a.Cause}): {Tokens(a.Written)} written, {P(a.Points)} points"));
        });
        text.AppendLine();

        // 4. The guards.
        var warm = report.KeepWarm;
        var missedReloads = avoidable.Count(a => a.Kind == AuditSuspect.KeepWarmMissed);
        text.AppendLine(warm.Pings == 0
            ? "Keep-warm: no pings in this range."
            // Two decimals: pings are nearly free, and "0.0 points" beside 51 of them reads as a fault, not a finding.
            : $"Keep-warm: {warm.Pings} {Plural(warm.Pings, "ping")} to {warm.Tasks} {Plural(warm.Tasks, "task")}, {warm.Points.ToString("0.00", CultureInfo.InvariantCulture)} points"
              + (warm.Missed > 0 ? $"; {warm.Missed} missed the cache" : "")
              + (missedReloads > 0 ? $"; {missedReloads} cold {Plural(missedReloads, "reload")} it should have caught (above)." : "; no cold reload it should have caught."));
        var compaction = report.Compaction;
        // The compactions only the transcripts record.
        var unlogged = compaction.Unlogged == 0 ? ""
            : $" The transcripts record {compaction.Unlogged} {(compaction.Count > 0 ? "more" : Plural(compaction.Unlogged, "compaction"))}, {compaction.Automatic} of them automatic"
              + (compaction.UnloggedBefore > 0 ? $", from {Tokens(compaction.UnloggedBefore)} of context" : "")
              + ".";
        // What compacting itself cost. Most of it can be plain input, so that is named too.
        var own = compaction.Own is { Count: > 0 } calls
            ? $" The compactions' own calls (subagents' included), {calls.Count} in this range and counted above, cost {P(calls.Points)} points: "
              + $"{Tokens(calls.Written)} written, {Tokens(calls.Read)} read from the cache and {Tokens(calls.Input)} sent uncached."
            : compaction.Count + compaction.Unlogged > 0 ? " None of the compactions' own calls is recorded in this range." : "";
        text.AppendLine((compaction.Count == 0
            ? "Compaction: none before a resume in this range."
            : $"Compaction: {compaction.Count} before a resume; they cut {Tokens(compaction.Before)} of context to {Tokens(compaction.After)}, "
              + $"so the resumes wrote {P(compaction.Points)} points where about {P(compaction.Saved)} more would have gone uncompacted.") + unlogged + own);
        var pace = report.Pace;
        text.Append(pace.CrossedAt.Match(
            at => $"Pace: the meter read {ReserveLine}% or more from {Time(at)}; after that Deskbar's own spent {P(pace.DeskbarPast)} points, yours {P(pace.YoursPast)}"
                  + (pace.UnknownPast > 0 ? $", unknown {P(pace.UnknownPast)}." : "."),
            () => $"Pace: the meter stayed under {ReserveLine}% in this range."));
        return text.ToString();
    }

    static string SideWord(AuditSide side) => side switch
    {
        AuditSide.Deskbar => "Deskbar",
        AuditSide.Yours => "yours",
        _ => "unknown",
    };

    static string SuspectWords(AuditSuspect kind, int count) => kind switch
    {
        AuditSuspect.KeepWarmMissed => $"cold {Plural(count, "reload")} keep-warm should have caught",
        AuditSuspect.NotCompacted => $"large {Plural(count, "reload")} not compacted first",
        _ => $"{Plural(count, "wake")} that found nothing to do",
    };

    static string Plural(int count, string word) => count == 1 ? word : word + "s";

    // 1234567 as "1.2M", 45678 as "46K", 512 as "512".
    static string Tokens(long tokens) =>
        tokens >= 1_000_000 ? (tokens / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M"
        : tokens >= 1_000 ? (tokens / 1_000.0).ToString("0", CultureInfo.InvariantCulture) + "K"
        : tokens.ToString(CultureInfo.InvariantCulture);

    // Words fit for a table cell: no pipe, no line break.
    static string Cell(string text) => text.Replace('|', '/').Replace('\n', ' ').Replace('\r', ' ');

    static string Short(string sessionId) => sessionId.Length > 8 ? sessionId[..8] : sessionId;
}
