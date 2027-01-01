using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE USAGE DIGEST (section 4 of docs/superpowers/specs/2026-11-29-usage-watch-design.md, Deskbar task 5037cb22, step 2 of
// the usage watch). On 2026-11-29 the session of the parent task (a7604100, "what used 64% of the session limit so soon
// after the reset") built these tables by hand from every transcript of the morning: the window, the spend by the road
// that woke each session, the sessions that spent the most, and the wakes that reloaded a whole conversation to do
// almost nothing. The answer was in those tables (40% went to limit resumes, a third to first-call reloads), so the
// investigation starts from them: Deskbar writes them as code, as the first line on the investigation's task, and the
// investigator session only checks them against the transcripts and judges. With the hold, they are often all Petre
// needs.
//
// PURE: calls in, markdown out. The App reads the transcripts (every one written since the window began), names each
// call's cause from the wake ledger (WakeLedger.Attribute over the turn starts ClaudeTurns reads) and the keep-warm pings
// from the usage log (UsageAudit.WithKeepWarm: the ledger has no entry for them, so they would read as "typed", report
// #211), labels each session by its task, and hands it all here.
//
// POINTS. The window's own unit is a percent of it (a "point"); what a call costs is in dollars at API prices. A point here
// is dollars without cache reads at one rate (UsageReckoning.Counting): the rate the trip was counted at, which the audit
// under the digest takes too, so the alarm, its task's title and both comments give one figure for one spend (reports
// #159, #188 and #201). The dollars shown beside the points include the cache reads.

/// <summary>
/// What started an investigation: a burst signal that tripped, when, and its numbers in words ("18 points in 15
/// minutes"). The usage alarm makes these, and `usage investigate` makes one by hand, with the signal
/// <see cref="UsageTrip.Manual"/>. <paramref name="Rate"/> is the rate the summary's points were counted at, which the
/// digest and the audit take over; none for a trip by hand, whose digest takes the audit's.
/// </summary>
public sealed record UsageTrip(DateTimeOffset At, string Signal, string Summary, ReckoningRate? Rate = null)
{
    /// <summary>The signal of a trip made by hand with `usage investigate`.</summary>
    public const string Manual = "manual";

    /// <summary>When Claude Code stopped the command, for the memory investigator's `low-memory-stop` trip: earlier than the trip, which waits for the session's turn to end.</summary>
    public DateTimeOffset? StoppedAt { get; init; }
}

/// <summary>
/// One call of a session, with the name of the road that woke the turn it belongs to (WakeLedger.CauseName: "limit-resume",
/// or "typed" when nothing of Deskbar's woke it) and, for a wake of Deskbar's, when that wake was issued. The wake's time
/// tells one wake's calls from the next one's on the same session. <paramref name="FollowUp"/> says the call fell in a
/// turn-end hook's follow-up charged to that wake (WakeLedger.Attribute's followUps): the wake's outcome may land there,
/// so a wake with such calls is never called empty (report #159, UsageDigest.IsEmpty).
/// </summary>
public sealed record DigestCall(string SessionId, UsageCall Call, string Cause, Maybe<DateTimeOffset> WokenAt, bool FollowUp = false);

/// <summary>A session that made calls in the window: its id, what it is (its task's short id and title, "manager"), and its transcript.</summary>
public sealed record DigestSession(string SessionId, string Label, string Transcript);

/// <summary>
/// Everything the digest is made of. <paramref name="BurstFrom"/> to <paramref name="At"/> is the burst the tables look at;
/// <paramref name="Calls"/> may reach back to the window's start, which only the window's own line uses.
/// <paramref name="Rate"/> is what every point here is counted at: the trip's own rate, else the audit's.
/// <paramref name="SpentElsewhere"/> is the points the reading rose beyond this machine's transcripts, when the alarm measured it.
/// </summary>
public sealed record DigestInput(
    DateTimeOffset At,
    DateTimeOffset BurstFrom,
    UsageWindow? FiveHour,
    ReckoningRate Rate,
    IReadOnlyList<UsageTrip> Trips,
    IReadOnlyList<DigestSession> Sessions,
    IReadOnlyList<DigestCall> Calls,
    Maybe<double> SpentElsewhere);

/// <summary>One row of the table by cause: how many sessions, calls and dollars the road's wakes spent in the burst.</summary>
public sealed record DigestCauseRow(string Cause, int Sessions, int Calls, decimal Dollars, double Share, double Points);

/// <summary>
/// One row of the top sessions: its label, the cause it spent most under, its calls, the cache its first call in the burst
/// wrote (a cold reload when it is <see cref="UsageDigest.ReloadTokens"/> or more) and what that call cost, its total, and
/// its transcript.
/// </summary>
public sealed record DigestSessionRow(
    string SessionId, string Label, string Cause, int Calls, long FirstWritten, decimal FirstDollars, decimal Dollars, string Transcript,
    double FirstPoints, double Points);

/// <summary>One wake of Deskbar's own that ended within <see cref="UsageDigest.EmptyWakeCalls"/> calls and still cost a point or more.</summary>
public sealed record DigestEmptyWake(string SessionId, string Label, string Cause, DateTimeOffset WokenAt, int Calls, decimal Dollars,
    double Points);

public static class UsageDigest
{
    /// <summary>How far back from a trip the burst's tables look (the longest window the signals use).</summary>
    public static readonly TimeSpan Burst = TimeSpan.FromMinutes(30);

    /// <summary>The five-hour window's length, to tell its start from its reset.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(5);

    /// <summary>A first call that writes this much cache or more is a cold reload of a whole conversation.</summary>
    public const long ReloadTokens = 100_000;

    /// <summary>A wake of Deskbar's that ended within this many calls did little (the signals' "empty wakes").</summary>
    public const int EmptyWakeCalls = 7;

    /// <summary>The number of sessions the top table lists.</summary>
    public const int TopSessions = 10;

    /// <summary>
    /// A wake whose last call is this recent may still be working, so it is not called empty yet: the burst's newest
    /// wakes would otherwise all look empty, having made one or two calls by the moment of the trip.
    /// </summary>
    public static readonly TimeSpan StillWorking = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The causes that are Petre's own doing, never Deskbar's: a turn he typed, his click, his comment, his message to the
    /// manager. Their names are the wake ledger's (WakeLedger.Name); an empty wake of these is no waste of Deskbar's.
    /// </summary>
    public static readonly IReadOnlySet<string> UsersOwn =
        new HashSet<string>(StringComparer.Ordinal) { WakeLedger.Typed, "user-start", "user-comment", "user-open", "user-message" };

    /// <summary>
    /// One session's calls from its transcript lines, each with the cause of the turn it belongs to: the turn starts
    /// (ClaudeTurns) and the wake ledger's entries go through WakeLedger.Attribute, so a call in a turn Deskbar woke names
    /// that wake and its time, and any other is "typed". Only calls from <paramref name="since"/> on are kept.
    /// </summary>
    public static IReadOnlyList<DigestCall> CallsOf(string sessionId, IReadOnlyList<string> lines, IEnumerable<WakeEntry> entries,
        DateTimeOffset since)
    {
        var calls = ClaudeUsage.CallsOf(lines).Where(call => call.At >= since).OrderBy(call => call.At).ToList();
        return Attributed(sessionId, calls, ClaudeTurns.PromptsOf(lines), ClaudeTurns.LaunchesOf(lines), entries);
    }

    /// <summary>
    /// These calls of one session, each with its cause: the one place the digest, the audit and the usage alarm
    /// (ClaudeSessions.Alarm, which reads the transcripts as they grow) tie a call to a wake. A helper agent's call counts in
    /// the turn that started the helper, however many turns began since (report #213: the user's answer started helpers that
    /// ran for half an hour, a watch nudge began the next turn six minutes in, and their whole spend read as the nudge's).
    /// </summary>
    public static IReadOnlyList<DigestCall> Attributed(string sessionId, IReadOnlyList<UsageCall> calls, IReadOnlyList<TurnPrompt> prompts,
        IReadOnlyList<HelperLaunch> launches, IEnumerable<WakeEntry> entries)
    {
        var helpers = ClaudeTurns.HelpersOf(prompts, launches);
        var causes = WakeLedger.Attribute(entries, sessionId, ClaudeTurns.StartsOf(prompts), calls.Select(helpers.CountsAt),
            ClaudeTurns.FollowUpsOf(prompts), helpers.HandBacks);
        return calls.Zip(causes, (call, cause) =>
                new DigestCall(sessionId, call, WakeLedger.CauseName(cause.Cause), cause.Cause.Map(entry => entry.At), cause.FollowUp))
            .ToList();
    }

    /// <summary>
    /// Every session's calls, each call once. A fork's transcript repeats its parent's lines, keys and times included, so
    /// one call can sit in two sessions; the session given first keeps it, so give them oldest transcript first. The alarm,
    /// the digest and the audit all take their calls through here, or a fork would make their sums differ (report #201).
    /// </summary>
    public static IReadOnlyList<DigestCall> Once(IEnumerable<DigestCall> calls) => calls.DistinctBy(c => c.Call.Key).ToList();

    /// <summary>The calls of the burst (from BurstFrom to At).</summary>
    public static IReadOnlyList<DigestCall> InBurst(DigestInput input) =>
        input.Calls.Where(c => c.Call.At >= input.BurstFrom && c.Call.At <= input.At).ToList();

    // What this machine called since the window began, up to the digest's moment.
    static IReadOnlyList<DigestCall> WindowCalls(DigestInput input, UsageWindow window) =>
        input.Calls.Where(c => c.Call.At >= window.ResetsAt - Window && c.Call.At <= input.At).ToList();

    /// <summary>The burst's spend by cause, the largest first.</summary>
    public static IReadOnlyList<DigestCauseRow> ByCause(DigestInput input)
    {
        var burst = InBurst(input);
        var total = PointsOf(input, burst);
        return burst.GroupBy(c => c.Cause)
            .Select(g => new DigestCauseRow(g.Key, g.Select(c => c.SessionId).Distinct().Count(), g.Count(),
                g.Sum(c => c.Call.Dollars), total == 0 ? 0 : PointsOf(input, g) / total, PointsOf(input, g)))
            .OrderByDescending(row => row.Points).ThenBy(row => row.Cause, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The sessions that spent most in the burst, at most <see cref="TopSessions"/>, the largest first.</summary>
    public static IReadOnlyList<DigestSessionRow> Top(DigestInput input)
    {
        var meta = input.Sessions.ToDictionary(s => s.SessionId, StringComparer.Ordinal);
        return InBurst(input).GroupBy(c => c.SessionId, StringComparer.Ordinal)
            .Select(g =>
            {
                var calls = g.OrderBy(c => c.Call.At).ToList();
                // What the session itself wrote first: a compaction's own call before it would hide a cold reload,
                // and one alone in the burst would read as one, so then this is 0.
                var first = calls.TryFirst(c => !c.Call.Compaction).Map(c => c.Call);
                var main = calls.GroupBy(c => c.Cause).OrderByDescending(byCause => PointsOf(input, byCause)).First().Key;
                var session = meta.GetValueOrDefault(g.Key);
                return new DigestSessionRow(g.Key, session?.Label ?? Short(g.Key), main, calls.Count, first.Map(c => c.Written).GetValueOrDefault(0), first.Map(c => c.Dollars).GetValueOrDefault(0),
                    calls.Sum(c => c.Call.Dollars), session?.Transcript ?? "",
                    first.Map(c => UsageReckoning.PointsOf([c], input.Rate)).GetValueOrDefault(0), PointsOf(input, calls));
            })
            .OrderByDescending(row => row.Points).ThenBy(row => row.SessionId, StringComparer.Ordinal)
            .Take(TopSessions)
            .ToList();
    }

    /// <summary>
    /// THE EMPTY-WAKE RULE, the one place the digest and the usage audit's "nothing to do" both decide it (report #159: they
    /// used to decide it apart, each at its own rate, and disagreed on the same wake). A wake of Deskbar's is empty when it
    /// made at most <see cref="EmptyWakeCalls"/> calls, cost a point or more (a hair under, for the alarm's float sums), is
    /// not still working at <paramref name="at"/>, and did no work in a turn-end follow-up. A follow-up charged to the wake
    /// is where its outcome often lands (the woken turn ends, the hook asks it to record the result, and it asks the user
    /// for a deploy there), but the hook also follows nearly every turn on an In-progress task, and a session that only
    /// "stops without saying anything" answers it in one call (review of the branch: 278 such nudges in a week). So only a
    /// follow-up of <see cref="FollowUpWork"/> calls or more, a tool call and its reply, counts as the outcome landing.
    /// </summary>
    public static bool IsEmpty(int calls, double points, int followUpCalls, DateTimeOffset lastCall, DateTimeOffset at) =>
        calls <= EmptyWakeCalls && points >= 1 - 1e-9 && followUpCalls < FollowUpWork && at - lastCall >= StillWorking;

    /// <summary>The calls a turn-end follow-up makes when it does something (a command and the reply after it): see IsEmpty.</summary>
    public const int FollowUpWork = 2;

    /// <summary>What calls cost in points, at the input's rate.</summary>
    public static double PointsOf(DigestInput input, IEnumerable<DigestCall> calls) =>
        UsageReckoning.PointsOf(calls.Select(c => c.Call), input.Rate);

    /// <summary>
    /// The wakes of Deskbar's own in the burst that the empty-wake rule (<see cref="IsEmpty"/>) calls empty, the costliest
    /// first.
    /// Deskbar's own means the audit's side (UsageAudit.SideOf), so the manager's relay of the user's words is the user's
    /// in both comments.
    /// </summary>
    public static IReadOnlyList<DigestEmptyWake> EmptyWakes(DigestInput input)
    {
        var labels = input.Sessions.ToDictionary(s => s.SessionId, s => s.Label, StringComparer.Ordinal);
        // A wake's calls are taken from the whole list, not the burst's: one that began before the burst and went on into
        // it made more calls than the burst shows.
        return input.Calls
            // A compaction's own call is no step of the wake, and its price is not the wake's either. Nor is a keep-warm
            // ping's, whose turn can fold into the wake before it (the audit leaves it out too, UsageAudit.Avoidable).
            .Where(c => c.WokenAt.HasValue && !c.Call.Compaction && c.Cause != UsageAudit.KeepWarm && UsageAudit.SideOf(c.Cause) == AuditSide.Deskbar)
            .GroupBy(c => (c.SessionId, WokenAt: c.WokenAt.Value))
            .Where(g => g.Key.WokenAt >= input.BurstFrom && g.Key.WokenAt <= input.At)
            .Select(g => (Wake: g.Key, Calls: g.ToList()))
            .Select(w => (w.Wake, w.Calls, Points: PointsOf(input, w.Calls)))
            .Where(w => IsEmpty(w.Calls.Count, w.Points, w.Calls.Count(c => c.FollowUp), w.Calls.Max(c => c.Call.At), input.At))
            .Select(w => new DigestEmptyWake(w.Wake.SessionId, labels.GetValueOrDefault(w.Wake.SessionId) ?? Short(w.Wake.SessionId),
                w.Calls[0].Cause, w.Wake.WokenAt, w.Calls.Count, w.Calls.Sum(c => c.Call.Dollars), w.Points))
            .OrderByDescending(w => w.Points)
            .ToList();
    }

    /// <summary>
    /// The digest as markdown, the first line Deskbar writes on the investigation's task: the window, the trips, the
    /// table by cause, the top sessions, the empty wakes, the reloads and what was spent elsewhere. Times in
    /// <paramref name="zone"/> (the machine's own, as everything Petre reads).
    /// </summary>
    public static string Markdown(DigestInput input, TimeZoneInfo zone)
    {
        // Dollars with the cache reads in them, and the points beside them.
        string Money(decimal dollars, double points) => $"${dollars:0.00} ({points:0.0} pt)";
        string Spent(IReadOnlyCollection<DigestCall> calls) => Money(calls.Sum(c => c.Call.Dollars), PointsOf(input, calls));
        string Time(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

        var burst = InBurst(input);
        var causes = ByCause(input);
        var top = Top(input);
        var empty = EmptyWakes(input);
        var reloads = burst.Where(c => c.Call.Written >= ReloadTokens && !c.Call.Compaction).ToList();
        var compactions = burst.Where(c => c.Call.Compaction).ToList();
        var text = new StringBuilder();
        text.AppendLine("Usage digest (Deskbar's own tables, from this machine's transcripts, the wake ledger and the usage log).");
        text.AppendLine();

        // The window: its start and reset, what the reading says is used, and the rate.
        text.AppendLine(input.FiveHour is { } window && !window.ResetBy(input.At)
            ? $"Window: {Time(window.ResetsAt - Window)} to {Time(window.ResetsAt)}, {window.Percent}% used as read at {Time(window.ReadAt)}, "
              + $"{Spent(WindowCalls(input, window))} spent on this machine since it began."
            : "Window: no current reading of the five-hour window.");
        text.AppendLine($"Points: dollars without cache reads, at {UsageReckoning.Words(input.Rate)}. The alarm and the usage audit below count at the same rate.");
        text.AppendLine();

        text.AppendLine("Trips:");
        input.Trips.ToList().ForEach(trip =>
        {
            text.AppendLine($"- {Time(trip.At)} {trip.Signal}: {trip.Summary}");
        });
        // The alarm measures fifteen minutes at most for a stretch of spending and leaves a typed resume's reload out, so a
        // session's total in the tables is rightly the larger one; unsaid, it reads as a third price for one spend.
        text.AppendLine($"The tables below cover {Time(input.BurstFrom)} to {Time(input.At)} and every call in it, so they can show more than a trip's own stretch."
            // Right after a reset the trip's fifteen minutes reach into the window before; the audit's range does not.
            + (input.FiveHour is { } current && !current.ResetBy(input.At) && input.BurstFrom < current.ResetsAt - Window
                ? $" The audit starts at the reset, {Time(current.ResetsAt - Window)}, so it leaves out what came before it."
                : ""));
        text.AppendLine();

        text.AppendLine($"Burst {Time(input.BurstFrom)} to {Time(input.At)}: {burst.Count} calls by "
            + $"{burst.Select(c => c.SessionId).Distinct().Count()} sessions, {Spent(burst)}.");
        text.AppendLine();
        if (causes.Count > 0)
        {
            text.AppendLine("| Woken by | Sessions | Calls | Spent | Share |");
            text.AppendLine("|---|--:|--:|--:|--:|");
            causes.ToList().ForEach(row =>
                text.AppendLine($"| {row.Cause} | {row.Sessions} | {row.Calls} | {Money(row.Dollars, row.Points)} | {row.Share * 100:0}% |"));
            text.AppendLine();
        }

        if (top.Count > 0)
        {
            text.AppendLine("Top sessions:");
            text.AppendLine();
            // A row is one session, named by its task, so the heading is the audit table's; the transcript tells two sessions of one task apart (report #219).
            text.AppendLine("| Task | Woken by | Calls | First call wrote | Spent | Transcript |");
            text.AppendLine("|---|---|--:|--:|--:|---|");
            top.ToList().ForEach(row => text.AppendLine(
                $"| {Cell(row.Label)} | {row.Cause} | {row.Calls} | {Tokens(row.FirstWritten)} ({Money(row.FirstDollars, row.FirstPoints)}) | {Money(row.Dollars, row.Points)} | `{Cell(row.Transcript)}` |"));
            text.AppendLine();
        }

        text.AppendLine(reloads.Count == 0
            ? "Cold reloads: none."
            : $"Cold reloads ({Tokens(ReloadTokens)} or more written in one call): {reloads.Count}, {Spent(reloads)}, "
              + $"{(PointsOf(input, burst) is var all && all > 0 ? PointsOf(input, reloads) / all * 100 : 0):0}% of the burst.");
        // Counted in every table above, under the turn it ran in; named here, since no table says which calls they are.
        if (compactions.Count > 0) text.AppendLine($"Compactions' own calls: {compactions.Count}, {Spent(compactions)}.");
        text.AppendLine(empty.Count == 0
            ? $"Empty wakes (Deskbar's own, {EmptyWakeCalls} calls or fewer, a point or more): none."
            : $"Empty wakes (Deskbar's own, {EmptyWakeCalls} calls or fewer, a point or more): {empty.Count}, {Money(empty.Sum(w => w.Dollars), empty.Sum(w => w.Points))}.");
        empty.Take(TopSessions).ToList().ForEach(w =>
            text.AppendLine($"- {Time(w.WokenAt)} {w.Cause} woke {Cell(w.Label)}: {w.Calls} calls, {Money(w.Dollars, w.Points)}"));
        text.Append(input.SpentElsewhere.Match(
            points => $"Spent elsewhere: the reading rose {points:0.0} points beyond what this machine's transcripts explain.",
            () => "Spent elsewhere: not measured."));
        return text.ToString();
    }

    // "412K", "1.2M": a token count a person can read at a glance.
    static string Tokens(long tokens) =>
        tokens >= 1_000_000 ? $"{tokens / 1_000_000.0:0.0}M" : tokens >= 1_000 ? $"{tokens / 1_000.0:0}K" : tokens.ToString(CultureInfo.InvariantCulture);

    // A table cell cannot hold a pipe or a line break.
    static string Cell(string text) => text.ReplaceLineEndings(" ").Replace("|", "\\|", StringComparison.Ordinal);

    static string Short(string sessionId) => sessionId.Length > 8 ? sessionId[..8] : sessionId;
}

/// <summary>
/// One user line of a session's own transcript: its prompt, when, whether it is a turn-end hook's feedback
/// (ClaudeTurns.FollowUpsOf), and the sender it names when it is a message from another agent, such as a helper's hand-back.
/// </summary>
public readonly record struct TurnPrompt(string PromptId, DateTimeOffset At, bool FollowUp = false, string? From = null);

/// <summary>
/// A helper agent given work: its id, the prompt of the session's turn that gave it, and when. A helper has one for its
/// start and one for every message its session sent it later.
/// </summary>
public readonly record struct HelperLaunch(string Helper, string PromptId, DateTimeOffset At);

/// <summary>
/// Which turns a session's helper agents work for (ClaudeTurns.HelpersOf). <paramref name="HandBacks"/>: the turns a helper's
/// hand-back began, each with when the turn that gave the helper its work began. <paramref name="Given"/>: the same for each
/// time a helper was given work, by the helper's id, oldest first.
/// </summary>
public sealed record HelperTurns(
    IReadOnlyDictionary<DateTimeOffset, DateTimeOffset> HandBacks,
    IReadOnlyDictionary<string, IReadOnlyList<(DateTimeOffset At, DateTimeOffset Turn)>> Given)
{
    /// <summary>When a call counts for attribution: the start of the turn that gave its helper the work, or its own time.</summary>
    public DateTimeOffset CountsAt(UsageCall call) => TurnOf(call.Helper, call.At).GetValueOrDefault(call.At);

    /// <summary>The start of the turn whose work this helper was on at that moment; none for a helper not known then.</summary>
    public Maybe<DateTimeOffset> TurnOf(string? helper, DateTimeOffset at) =>
        helper is not null && Given.TryGetValue(helper, out var given)
            ? given.Where(g => g.At <= at).TryLast().Map(g => g.Turn)
            : Maybe<DateTimeOffset>.None;
}

/// <summary>
/// When each turn of a session began, read from its transcript: every prompt (the user's, a resume's message, a hook's
/// nudge, a comment waiter's wake) is written as `user` lines carrying one promptId, and the first of them is when the
/// turn began. The wake ledger's attribution (WakeLedger.Attribute) takes these as its turn starts. Lines from a
/// subagent (isSidechain) are not the session's turns.
/// </summary>
/// <remarks>
/// TURN-END FOLLOW-UPS (report #159, Deskbar task a133662d). When Deskbar's Stop hook blocks a turn's end ("Deskbar, as
/// your turn ended: ... run task ask"), Claude Code writes the hook's words as a new prompt, an isMeta user line opening
/// "Stop hook feedback:" with a promptId of its own (measured 2026-12-20 on Claude Code 2.1.351 transcripts). That is a
/// turn start like any other, but it is not new work: it is the woken turn finishing, and often where its outcome lands
/// (the session asks the user for a deploy there). <see cref="FollowUpsOf(IEnumerable{string})"/> names those starts, so
/// WakeLedger.Attribute can charge such a turn to the wake before it rather than read it as "typed".
///
/// HELPERS (report #213, Deskbar task 1a6665a7; measured 2026-12-30 on 195 helpers of a week, Claude Code 2.1.358). A
/// helper agent's own transcript opens with its instructions, a user line whose promptId is the turn that started it. A
/// message its session sends it later is a user line with origin kind "coordinator" and the sending turn's promptId. NO
/// OTHER line of a helper says whose work it does: a tool result's line, and the harness's reminders, carry the promptId of
/// whatever turn the session is in by then. When a helper is done, its hand-back opens a turn of the session's with a
/// promptId of its own, whose line names the helper: in origin.from, or only in its text when a reminder came first.
///
/// A COMPACTION'S SUMMARY says nothing about when a turn began (the same report). Claude Code can prepare one ahead, and
/// writes it into the turn that uses it with that turn's promptId and the time it was PREPARED: 55 minutes before the turn
/// in the reported session, and earlier than its turn in 20 of a week's 76. Every such turn had lines of its own, so the
/// summary's line is left out.
/// </remarks>
public static class ClaudeTurns
{
    /// <summary>How a turn-end hook's feedback opens in the transcript (ClaudeChat reads the same words).</summary>
    public const string StopHookFeedback = "Stop hook feedback:";

    public static IReadOnlyList<DateTimeOffset> StartsOf(IEnumerable<string> lines) => StartsOf(PromptsOf(lines));

    /// <summary>
    /// The turn starts of prompts already picked out of a transcript, read in pieces (UsageReader keeps them as a file
    /// grows, for the usage alarm, docs/superpowers/specs/2026-11-29-usage-watch-design.md section 2): each prompt starts
    /// at its first line, wherever the pieces were cut.
    /// </summary>
    public static IReadOnlyList<DateTimeOffset> StartsOf(IEnumerable<TurnPrompt> prompts) =>
        prompts
            .GroupBy(p => p.PromptId, StringComparer.Ordinal)
            .Select(g => g.Min(p => p.At))
            .Order()
            .ToList();

    /// <summary>The turn starts (as <see cref="StartsOf(IEnumerable{string})"/> gives them) that a turn-end hook's feedback began: see the remarks.</summary>
    public static IReadOnlySet<DateTimeOffset> FollowUpsOf(IEnumerable<string> lines) => FollowUpsOf(PromptsOf(lines));

    /// <summary>The same from prompts read in pieces: a prompt whose first line is a turn-end hook's feedback.</summary>
    public static IReadOnlySet<DateTimeOffset> FollowUpsOf(IEnumerable<TurnPrompt> prompts) =>
        prompts
            .GroupBy(p => p.PromptId, StringComparer.Ordinal)
            .Select(g => g.MinBy(p => p.At))
            .Where(first => first.FollowUp)
            .Select(first => first.At)
            .ToHashSet();

    /// <summary>Which turns the session's helpers work for, from its prompts and its helpers' launches: see the remarks.</summary>
    public static HelperTurns HelpersOf(IReadOnlyList<TurnPrompt> prompts, IReadOnlyList<HelperLaunch> launches)
    {
        var starts = prompts.GroupBy(p => p.PromptId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Min(p => p.At), StringComparer.Ordinal);
        // A turn too old to be among the prompts read (UsageReader.ForgetBefore) is stood for by the moment the work was given.
        var given = launches.GroupBy(l => l.Helper, StringComparer.Ordinal)
            .ToDictionary(g => g.Key,
                g => (IReadOnlyList<(DateTimeOffset, DateTimeOffset)>)g.OrderBy(l => l.At)
                    .Select(l => (l.At, starts.TryGetValue(l.PromptId, out var start) ? start : l.At)).ToList(),
                StringComparer.Ordinal);
        var turns = new HelperTurns(new Dictionary<DateTimeOffset, DateTimeOffset>(), given);
        // Only a line at the turn's very start makes it a hand-back's turn: a message that came in the middle of a turn did
        // not begin it. A sender that is no helper of this session's (another session) leaves the turn as it was.
        var handBacks = prompts
            .Where(p => p.From is not null && p.At == starts[p.PromptId])
            .Select(p => (p.At, Turn: turns.TurnOf(p.From, p.At)))
            .Where(p => p.Turn.HasValue && p.Turn.Value < p.At)
            .DistinctBy(p => p.At)
            .ToDictionary(p => p.At, p => p.Turn.Value);
        return turns with { HandBacks = handBacks };
    }

    /// <summary>
    /// Each time a helper was given work, from its own transcript's lines (see the remarks): its first line, and each message
    /// its session sent it after. <paramref name="known"/>: the launches of lines read before these, for a transcript read in
    /// pieces; only new ones are returned.
    /// </summary>
    public static IReadOnlyList<HelperLaunch> LaunchesOf(IEnumerable<string> lines, IReadOnlyList<HelperLaunch>? known = null) =>
        lines.Select(LaunchOf).Where(l => l.HasValue).Select(l => l.Value)
            .Aggregate((Seen: (known ?? []).Select(l => l.Helper).ToImmutableHashSet(StringComparer.Ordinal), Found: ImmutableList<HelperLaunch>.Empty),
                (state, l) => l.Again || !state.Seen.Contains(l.Launch.Helper)
                    ? (state.Seen.Add(l.Launch.Helper), state.Found.Add(l.Launch))
                    : state)
            .Found;

    // A user line of a helper's transcript, and whether it is a message its session sent it; none for any other line. The
    // record of Claude Code's own calls is no helper's (a compaction keeps the turn it ran in).
    static Maybe<(HelperLaunch Launch, bool Again)> LaunchOf(string line) =>
        line.Contains("\"agentId\"", StringComparison.Ordinal)
            ? UserLine(line, sidechain: true, (root, prompt, at) =>
                    root.TryGetProperty("agentId", out var agent) && agent.ValueKind == JsonValueKind.String && agent.GetString() != SubagentFiles.ModelCalls
                        ? Maybe.From((new HelperLaunch(agent.GetString()!, prompt, at), OriginOf(root, "kind") == "coordinator"))
                        : Maybe<(HelperLaunch, bool)>.None)
                .Bind(found => found)
            : Maybe<(HelperLaunch, bool)>.None;

    /// <summary>Every user line's prompt (TurnPrompt), in the order the lines come, sidechain lines left out.</summary>
    public static IReadOnlyList<TurnPrompt> PromptsOf(IEnumerable<string> lines) =>
        lines.Select(PromptOf).Where(p => p.HasValue).Select(p => p.Value).ToList();

    static Maybe<TurnPrompt> PromptOf(string line) =>
        UserLine(line, sidechain: false, (root, prompt, at) => new TurnPrompt(prompt, at, IsFollowUp(root), SenderOf(root)));

    // What `read` makes of a user line, given its promptId and time; none for any other line, and for one on the other side
    // of `sidechain`. The cheap string test first, as ClaudeUsage does.
    static Maybe<T> UserLine<T>(string line, bool sidechain, Func<JsonElement, string, DateTimeOffset, T> read)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.Contains("\"promptId\"", StringComparison.Ordinal)
            || !line.Contains("\"user\"", StringComparison.Ordinal))
            return Maybe<T>.None;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                   && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "user"
                   && !(root.TryGetProperty("isCompactSummary", out var summary) && summary.ValueKind == JsonValueKind.True)
                   && (root.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True) == sidechain
                   && root.TryGetProperty("promptId", out var prompt) && prompt.ValueKind == JsonValueKind.String
                   && root.TryGetProperty("timestamp", out var stamp) && stamp.ValueKind == JsonValueKind.String
                   && DateTimeOffset.TryParse(stamp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                ? Maybe.From(read(root, prompt.GetString()!, at.ToUniversalTime()))
                : Maybe<T>.None;
        }
        catch (JsonException)
        {
            return Maybe<T>.None;
        }
    }

    static string? OriginOf(JsonElement root, string name) =>
        root.TryGetProperty("origin", out var origin) && origin.ValueKind == JsonValueKind.Object
        && origin.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // Who sent a message from another agent: its origin says so, or its text does ("Another Claude session sent a message:",
    // then <agent-message from="...">), which is all a hand-back has when a reminder line came before it in its turn.
    static string? SenderOf(JsonElement root) =>
        OriginOf(root, "kind") == "peer" && OriginOf(root, "from") is { } from ? from
        : TextOf(root) is { } text && text.StartsWith(SentMessage, StringComparison.Ordinal)
          && text.IndexOf(SenderTag, StringComparison.Ordinal) is >= 0 and var tag
          && text.IndexOf('"', tag + SenderTag.Length) is > 0 and var end
            ? text[(tag + SenderTag.Length)..end]
            : null;

    const string SentMessage = "Another Claude session sent a message:";
    const string SenderTag = "<agent-message from=\"";

    // A turn-end hook's feedback: an isMeta line whose text (a plain string, or the first text block) opens with the
    // hook's words. A line that only mentions a Stop hook somewhere inside is not one (ClaudeChat's rule, measured 11-30).
    static bool IsFollowUp(JsonElement root) =>
        root.TryGetProperty("isMeta", out var meta) && meta.ValueKind == JsonValueKind.True
        && TextOf(root)?.TrimStart().StartsWith(StopHookFeedback, StringComparison.Ordinal) == true;

    // A line's text: its content as a plain string, or the first text block of it.
    static string? TextOf(JsonElement root) =>
        !(root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
          && message.TryGetProperty("content", out var content)) ? null
        : content.ValueKind switch
        {
            JsonValueKind.String => content.GetString(),
            JsonValueKind.Array => content.EnumerateArray()
                .Where(block => block.ValueKind == JsonValueKind.Object
                    && block.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == "text"
                    && block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                .Select(block => block.GetProperty("text").GetString())
                .FirstOrDefault(),
            _ => null,
        };
}
