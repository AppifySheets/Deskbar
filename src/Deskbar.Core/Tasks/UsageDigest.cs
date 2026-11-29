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
// call's cause from the wake ledger (WakeLedger.Attribute over the turn starts ClaudeTurns reads), labels each session
// by its task, and hands it all here.
//
// POINTS. The window's own unit is a percent of it (a "point"); what a call costs is in dollars at API prices. k, the
// dollars per point, belongs to the pacing design's dead reckoning (pacing step 2), which is not built yet. Until it is,
// the digest works k out itself when the reading is high enough to make it meaningful: this machine's spend since the
// window began over the points the reading says are used. That is high when claude.ai or another computer spent from the
// same window (the "spent elsewhere" signal is the one that sees it), and the digest says it is an estimate. Below
// EstimateFrom it shows dollars only.

/// <summary>
/// What started an investigation: a burst signal that tripped, when, and its numbers in words ("18 points in 15
/// minutes"). The usage alarm (the design's section 2, a later step) will make these; until then `usage investigate`
/// makes one by hand, with the signal <see cref="UsageTrip.Manual"/>.
/// </summary>
public sealed record UsageTrip(DateTimeOffset At, string Signal, string Summary)
{
    /// <summary>The signal of a trip made by hand with `usage investigate`.</summary>
    public const string Manual = "manual";
}

/// <summary>
/// One call of a session, with the name of the road that woke the turn it belongs to (WakeLedger.CauseName: "limit-resume",
/// or "typed" when nothing of Deskbar's woke it) and, for a wake of Deskbar's, when that wake was issued. The wake's time
/// tells one wake's calls from the next one's on the same session.
/// </summary>
public sealed record DigestCall(string SessionId, UsageCall Call, string Cause, Maybe<DateTimeOffset> WokenAt);

/// <summary>A session that made calls in the window: its id, what it is (its task's short id and title, "manager"), and its transcript.</summary>
public sealed record DigestSession(string SessionId, string Label, string Transcript);

/// <summary>
/// Everything the digest is made of. <paramref name="BurstFrom"/> to <paramref name="At"/> is the burst the tables look at;
/// <paramref name="Calls"/> may reach back to the window's start, which only the window's own line uses.
/// <paramref name="DollarsPerPoint"/> is the pacing design's k when it is known; none lets the digest estimate it.
/// <paramref name="SpentElsewhere"/> is the points the reading rose beyond this machine's transcripts, when the alarm measured it.
/// </summary>
public sealed record DigestInput(
    DateTimeOffset At,
    DateTimeOffset BurstFrom,
    UsageWindow? FiveHour,
    Maybe<decimal> DollarsPerPoint,
    IReadOnlyList<UsageTrip> Trips,
    IReadOnlyList<DigestSession> Sessions,
    IReadOnlyList<DigestCall> Calls,
    Maybe<double> SpentElsewhere);

/// <summary>One row of the table by cause: how many sessions, calls and dollars the road's wakes spent in the burst.</summary>
public sealed record DigestCauseRow(string Cause, int Sessions, int Calls, decimal Dollars, double Share);

/// <summary>
/// One row of the top sessions: its label, the cause it spent most under, its calls, the cache its first call in the burst
/// wrote (a cold reload when it is <see cref="UsageDigest.ReloadTokens"/> or more) and what that call cost, its total, and
/// its transcript.
/// </summary>
public sealed record DigestSessionRow(
    string SessionId, string Label, string Cause, int Calls, long FirstWritten, decimal FirstDollars, decimal Dollars, string Transcript);

/// <summary>One wake of Deskbar's own that ended within <see cref="UsageDigest.EmptyWakeCalls"/> calls and still cost a point or more.</summary>
public sealed record DigestEmptyWake(string SessionId, string Label, string Cause, DateTimeOffset WokenAt, int Calls, decimal Dollars);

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

    /// <summary>The share of the window the reading must show before k is estimated from it (see the header).</summary>
    public const double EstimateFrom = 0.05;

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
        var causes = WakeLedger.Attribute(entries, sessionId, ClaudeTurns.StartsOf(lines), calls.Select(call => call.At));
        return calls.Zip(causes, (call, cause) =>
                new DigestCall(sessionId, call, WakeLedger.CauseName(cause.Cause), cause.Cause.Map(entry => entry.At)))
            .ToList();
    }

    /// <summary>The calls of the burst (from BurstFrom to At).</summary>
    public static IReadOnlyList<DigestCall> InBurst(DigestInput input) =>
        input.Calls.Where(c => c.Call.At >= input.BurstFrom && c.Call.At <= input.At).ToList();

    /// <summary>
    /// The dollars per point: the given k, or the window's spend on this machine over the points the reading shows used
    /// (an estimate, see the header); none while the reading is missing, stale (the window reset since) or too low.
    /// </summary>
    public static Maybe<(decimal Dollars, bool Estimated)> DollarsPerPoint(DigestInput input) =>
        input.DollarsPerPoint.HasValue
            ? Maybe.From((input.DollarsPerPoint.Value, false))
            : input.FiveHour is { } window && !window.ResetBy(input.At) && window.Utilization >= EstimateFrom
              && WindowDollars(input, window) is var spent && spent > 0
                ? Maybe.From((spent / (decimal)(window.Utilization * 100), true))
                : Maybe<(decimal, bool)>.None;

    // What this machine spent since the window began, up to the digest's moment.
    static decimal WindowDollars(DigestInput input, UsageWindow window) =>
        input.Calls.Where(c => c.Call.At >= window.ResetsAt - Window && c.Call.At <= input.At).Sum(c => c.Call.Dollars);

    /// <summary>The burst's spend by cause, the largest first.</summary>
    public static IReadOnlyList<DigestCauseRow> ByCause(DigestInput input)
    {
        var burst = InBurst(input);
        var total = burst.Sum(c => c.Call.Dollars);
        return burst.GroupBy(c => c.Cause)
            .Select(g => new DigestCauseRow(g.Key, g.Select(c => c.SessionId).Distinct().Count(), g.Count(),
                g.Sum(c => c.Call.Dollars), total == 0 ? 0 : (double)(g.Sum(c => c.Call.Dollars) / total)))
            .OrderByDescending(row => row.Dollars).ThenBy(row => row.Cause, StringComparer.Ordinal)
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
                var first = calls[0].Call;
                var main = calls.GroupBy(c => c.Cause).OrderByDescending(byCause => byCause.Sum(c => c.Call.Dollars)).First().Key;
                var session = meta.GetValueOrDefault(g.Key);
                return new DigestSessionRow(g.Key, session?.Label ?? Short(g.Key), main, calls.Count, first.Written, first.Dollars,
                    calls.Sum(c => c.Call.Dollars), session?.Transcript ?? "");
            })
            .OrderByDescending(row => row.Dollars).ThenBy(row => row.SessionId, StringComparer.Ordinal)
            .Take(TopSessions)
            .ToList();
    }

    /// <summary>
    /// The wakes of Deskbar's own in the burst that made at most <see cref="EmptyWakeCalls"/> calls and cost a point or
    /// more each (a dollar a point while k is unknown), and are not still working; the costliest first.
    /// </summary>
    public static IReadOnlyList<DigestEmptyWake> EmptyWakes(DigestInput input)
    {
        var point = DollarsPerPoint(input).Map(k => k.Dollars).GetValueOrDefault(1m);
        var labels = input.Sessions.ToDictionary(s => s.SessionId, s => s.Label, StringComparer.Ordinal);
        // A wake's calls are taken from the whole list, not the burst's: one that began before the burst and went on into
        // it made more calls than the burst shows.
        return input.Calls
            .Where(c => c.WokenAt.HasValue && !UsersOwn.Contains(c.Cause))
            .GroupBy(c => (c.SessionId, WokenAt: c.WokenAt.Value))
            .Where(g => g.Key.WokenAt >= input.BurstFrom && g.Key.WokenAt <= input.At)
            .Select(g => (Wake: g.Key, Calls: g.ToList()))
            .Where(w => w.Calls.Count <= EmptyWakeCalls
                && w.Calls.Sum(c => c.Call.Dollars) >= point
                && input.At - w.Calls.Max(c => c.Call.At) >= StillWorking)
            .Select(w => new DigestEmptyWake(w.Wake.SessionId, labels.GetValueOrDefault(w.Wake.SessionId) ?? Short(w.Wake.SessionId),
                w.Calls[0].Cause, w.Wake.WokenAt, w.Calls.Count, w.Calls.Sum(c => c.Call.Dollars)))
            .OrderByDescending(w => w.Dollars)
            .ToList();
    }

    /// <summary>
    /// The digest as markdown, the first line Deskbar writes on the investigation's task: the window, the trips, the
    /// table by cause, the top sessions, the empty wakes, the reloads and what was spent elsewhere. Times in
    /// <paramref name="zone"/> (the machine's own, as everything Petre reads).
    /// </summary>
    public static string Markdown(DigestInput input, TimeZoneInfo zone)
    {
        var k = DollarsPerPoint(input);
        string Money(decimal dollars) =>
            k.Match(found => $"${dollars:0.00} ({(double)(dollars / found.Dollars):0.0} pt)", () => $"${dollars:0.00}");
        string Time(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

        var burst = InBurst(input);
        var causes = ByCause(input);
        var top = Top(input);
        var empty = EmptyWakes(input);
        var reloads = burst.Where(c => c.Call.Written >= ReloadTokens).ToList();
        var text = new StringBuilder();
        text.AppendLine("Usage digest (Deskbar's own tables, from this machine's transcripts and the wake ledger).");
        text.AppendLine();

        // The window: its start and reset, what the reading says is used, and k.
        text.AppendLine(input.FiveHour is { } window && !window.ResetBy(input.At)
            ? $"Window: {Time(window.ResetsAt - Window)} to {Time(window.ResetsAt)}, {window.Percent}% used as read at {Time(window.ReadAt)}, "
              + $"{Money(WindowDollars(input, window))} spent on this machine since it began."
            : "Window: no current reading of the five-hour window.");
        text.AppendLine(k.Match(
            found => found.Estimated
                ? $"k: about ${found.Dollars:0.00} per point, estimated as this machine's spend over the reading (high if anything else spent from the window)."
                : $"k: ${found.Dollars:0.00} per point.",
            () => "k: not known yet (the reading is missing or under 5%), so amounts are in dollars only."));
        text.AppendLine();

        text.AppendLine("Trips:");
        input.Trips.ToList().ForEach(trip => text.AppendLine($"- {Time(trip.At)} {trip.Signal}: {trip.Summary}"));
        text.AppendLine();

        text.AppendLine($"Burst {Time(input.BurstFrom)} to {Time(input.At)}: {burst.Count} calls by "
            + $"{burst.Select(c => c.SessionId).Distinct().Count()} sessions, {Money(burst.Sum(c => c.Call.Dollars))}.");
        text.AppendLine();
        if (causes.Count > 0)
        {
            text.AppendLine("| Woken by | Sessions | Calls | Spent | Share |");
            text.AppendLine("|---|--:|--:|--:|--:|");
            causes.ToList().ForEach(row =>
                text.AppendLine($"| {row.Cause} | {row.Sessions} | {row.Calls} | {Money(row.Dollars)} | {row.Share * 100:0}% |"));
            text.AppendLine();
        }

        if (top.Count > 0)
        {
            text.AppendLine("Top sessions:");
            text.AppendLine();
            text.AppendLine("| Session | Woken by | Calls | First call wrote | Spent | Transcript |");
            text.AppendLine("|---|---|--:|--:|--:|---|");
            top.ToList().ForEach(row => text.AppendLine(
                $"| {Cell(row.Label)} | {row.Cause} | {row.Calls} | {Tokens(row.FirstWritten)} ({Money(row.FirstDollars)}) | {Money(row.Dollars)} | `{Cell(row.Transcript)}` |"));
            text.AppendLine();
        }

        text.AppendLine(reloads.Count == 0
            ? "Cold reloads: none."
            : $"Cold reloads ({Tokens(ReloadTokens)} or more written in one call): {reloads.Count}, {Money(reloads.Sum(c => c.Call.Dollars))}, "
              + $"{(burst.Sum(c => c.Call.Dollars) is var all && all > 0 ? reloads.Sum(c => c.Call.Dollars) / all * 100 : 0):0}% of the burst.");
        text.AppendLine(empty.Count == 0
            ? $"Empty wakes (Deskbar's own, {EmptyWakeCalls} calls or fewer, a point or more): none."
            : $"Empty wakes (Deskbar's own, {EmptyWakeCalls} calls or fewer, a point or more): {empty.Count}, {Money(empty.Sum(w => w.Dollars))}.");
        empty.Take(TopSessions).ToList().ForEach(w =>
            text.AppendLine($"- {Time(w.WokenAt)} {w.Cause} woke {Cell(w.Label)}: {w.Calls} calls, {Money(w.Dollars)}"));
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
public static class ClaudeTurns
{
    public static IReadOnlyList<DateTimeOffset> StartsOf(IEnumerable<string> lines) => StartsOf(PromptsOf(lines));

    /// <summary>
    /// The turn starts of prompts already picked out of a transcript, read in pieces (UsageReader keeps them as a file
    /// grows, for the usage alarm, docs/superpowers/specs/2026-11-29-usage-watch-design.md section 2): each prompt starts
    /// at its first line, wherever the pieces were cut.
    /// </summary>
    public static IReadOnlyList<DateTimeOffset> StartsOf(IEnumerable<(string PromptId, DateTimeOffset At)> prompts) =>
        prompts
            .GroupBy(p => p.PromptId, StringComparer.Ordinal)
            .Select(g => g.Min(p => p.At))
            .Order()
            .ToList();

    /// <summary>Every user line's promptId and time, in the order the lines come, sidechain lines left out.</summary>
    public static IReadOnlyList<(string PromptId, DateTimeOffset At)> PromptsOf(IEnumerable<string> lines) =>
        lines.Select(PromptOf).Where(p => p.HasValue).Select(p => p.Value).ToList();

    // A user line's promptId and time; none for any other line. The cheap string test first, as ClaudeUsage does.
    static Maybe<(string PromptId, DateTimeOffset At)> PromptOf(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.Contains("\"promptId\"", StringComparison.Ordinal)
            || !line.Contains("\"user\"", StringComparison.Ordinal))
            return Maybe<(string, DateTimeOffset)>.None;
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
                ? Maybe.From((prompt.GetString()!, at.ToUniversalTime()))
                : Maybe<(string, DateTimeOffset)>.None;
        }
        catch (JsonException)
        {
            return Maybe<(string, DateTimeOffset)>.None;
        }
    }
}
