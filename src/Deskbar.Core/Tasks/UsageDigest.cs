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
        var prompts = ClaudeTurns.PromptsOf(lines);
        var causes = WakeLedger.Attribute(entries, sessionId, ClaudeTurns.StartsOf(prompts), calls.Select(call => call.At),
            ClaudeTurns.FollowUpsOf(prompts));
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
    public static IReadOnlyList<DateTimeOffset> StartsOf(IEnumerable<(string PromptId, DateTimeOffset At, bool FollowUp)> prompts) =>
        prompts
            .GroupBy(p => p.PromptId, StringComparer.Ordinal)
            .Select(g => g.Min(p => p.At))
            .Order()
            .ToList();

    /// <summary>The turn starts (as <see cref="StartsOf(IEnumerable{string})"/> gives them) that a turn-end hook's feedback began: see the remarks.</summary>
    public static IReadOnlySet<DateTimeOffset> FollowUpsOf(IEnumerable<string> lines) => FollowUpsOf(PromptsOf(lines));

    /// <summary>The same from prompts read in pieces: a prompt whose first line is a turn-end hook's feedback.</summary>
    public static IReadOnlySet<DateTimeOffset> FollowUpsOf(IEnumerable<(string PromptId, DateTimeOffset At, bool FollowUp)> prompts) =>
        prompts
            .GroupBy(p => p.PromptId, StringComparer.Ordinal)
            .Select(g => g.MinBy(p => p.At))
            .Where(first => first.FollowUp)
            .Select(first => first.At)
            .ToHashSet();

    /// <summary>Every user line's promptId, time and whether it is a turn-end hook's feedback, in the order the lines come, sidechain lines left out.</summary>
    public static IReadOnlyList<(string PromptId, DateTimeOffset At, bool FollowUp)> PromptsOf(IEnumerable<string> lines) =>
        lines.Select(PromptOf).Where(p => p.HasValue).Select(p => p.Value).ToList();

    // A user line's promptId, time and follow-up flag; none for any other line. The cheap string test first, as ClaudeUsage does.
    static Maybe<(string PromptId, DateTimeOffset At, bool FollowUp)> PromptOf(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.Contains("\"promptId\"", StringComparison.Ordinal)
            || !line.Contains("\"user\"", StringComparison.Ordinal))
            return Maybe<(string, DateTimeOffset, bool)>.None;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                   && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "user"
                   && !(root.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True)
                   && root.TryGetProperty("promptId", out var prompt) && prompt.ValueKind == JsonValueKind.String
                   && root.TryGetProperty("timestamp", out var stamp) && stamp.ValueKind == JsonValueKind.String
                   && DateTimeOffset.TryParse(stamp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                ? Maybe.From((prompt.GetString()!, at.ToUniversalTime(), IsFollowUp(root)))
                : Maybe<(string, DateTimeOffset, bool)>.None;
        }
        catch (JsonException)
        {
            return Maybe<(string, DateTimeOffset, bool)>.None;
        }
    }

    // A turn-end hook's feedback: an isMeta line whose text (a plain string, or the first text block) opens with the
    // hook's words. A line that only mentions a Stop hook somewhere inside is not one (ClaudeChat's rule, measured 11-30).
    static bool IsFollowUp(JsonElement root) =>
        root.TryGetProperty("isMeta", out var meta) && meta.ValueKind == JsonValueKind.True
        && root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
        && message.TryGetProperty("content", out var content)
        && (content.ValueKind switch
        {
            JsonValueKind.String => content.GetString(),
            JsonValueKind.Array => content.EnumerateArray()
                .Where(block => block.ValueKind == JsonValueKind.Object
                    && block.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == "text"
                    && block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                .Select(block => block.GetProperty("text").GetString())
                .FirstOrDefault(),
            _ => null,
        })?.TrimStart().StartsWith(StopHookFeedback, StringComparison.Ordinal) == true;
}
