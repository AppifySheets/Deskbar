using System.Globalization;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHAT EACH SESSION SPENT SINCE A MOMENT (task 57d6d241): `deskbar.cmd task costs --window` and `task costs --since <time>`.
//
// `task costs` alone gives every task's all-time cost (TaskCost, recounted by the 5-minute cost scan), and that could not
// answer the question that started this, "why am I at 64% already?" (task a7604100): the meter is a five-hour window, and
// an all-time total says nothing about who spent inside it. The stored parts keep totals and per-day splits, not calls, so
// the answer comes from calls, and the calls are already in memory: the usage pacing's dead reckoning
// (ClaudeSessions.Reckoning.cs) reads every transcript in Claude Code's project folders written since its look-back, every
// 30 seconds while a session runs, and keeps each session's calls (its subagents' included) since that look-back. The look-back
// is at or before the window's start, so the window's calls are all there, the manager's and Petre's own sessions' too,
// which no task's cost counts. Answering from that copy keeps the command off the disk: the pipe is answered on the UI
// thread, and reading tens of megabytes of transcripts there would freeze the bar.
//
// Each call counts once (a forked session carries its parent's lines, so the session whose first call came first keeps a
// call both list), and goes to the task the session was joined to when it was made (TaskCosts.OwnerOf, the cost scan's own
// rule), or to no task. A session that worked for two tasks in the period gives a part per task.

/// <summary>
/// A session's calls in the period: the Claude Code project folder its transcript is in, when that transcript was created
/// (the earliest, for a session with a file in two folders), and the calls.
/// </summary>
public sealed record SessionCalls(string Project, DateTimeOffset Created, IReadOnlyList<UsageCall> Calls);

/// <summary>
/// What one session spent in the period for one task (or for none): its token kinds, dollars at API list prices, the number
/// of calls, and the first and last call's time.
/// </summary>
public sealed record SpentPart(
    string Session, string Project, Maybe<Guid> Task, long Input, long Written, long Read, long Output, decimal Dollars,
    int Calls, DateTimeOffset First, DateTimeOffset Last)
{
    /// <summary>Every token of the part's calls, prompt and output.</summary>
    public long Tokens => Input + Written + Read + Output;
}

/// <summary>
/// The answer to `task costs --window` or `--since`: the period (from <see cref="Since"/> to the calls read through
/// <see cref="Through"/>), whether it is the limit window and whether its start is worked out rather than read, the
/// five-hour reading it came from, and the parts, costliest first.
/// </summary>
public sealed record SpentSince(
    DateTimeOffset Since, DateTimeOffset Through, bool Window, bool EstimatedStart, UsageWindow? FiveHour,
    IReadOnlyList<SpentPart> Parts)
{
    public decimal Dollars => TaskCost.Rounded(Parts.Sum(p => p.Dollars));
    public long Tokens => Parts.Sum(p => p.Tokens);
    public int Calls => Parts.Sum(p => p.Calls);
}

public static class SpentSinceCosts
{
    /// <summary>
    /// The period's spend: since <paramref name="since"/> when one is given, otherwise since the current five-hour window's
    /// start (<see cref="WindowStart"/>). <paramref name="held"/> holds each session's calls since <paramref name="heldSince"/>
    /// and no earlier, so a period that starts before that is refused rather than answered short.
    /// </summary>
    public static Result<SpentSince> Of(IReadOnlyList<TaskItem> board, IReadOnlyDictionary<string, SessionCalls> held,
        DateTimeOffset heldSince, DateTimeOffset through, UsageWindow? fiveHour, DateTimeOffset now, Maybe<DateTimeOffset> since)
    {
        var start = since.Match(
            at => (At: at, Estimated: false),
            () => WindowStart(fiveHour, now, held.Values.SelectMany(s => s.Calls)));
        // The window's own start is never before the look-back the calls were read from (UsageReckoning.LookBack), but an
        // estimate in a quiet spell could land a hair before it; the calls before the look-back are not held, so it starts
        // there instead, marked as estimated.
        var period = since.HasNoValue && start.At < heldSince ? (At: heldSince, Estimated: true) : start;
        return period.At < heldSince
            ? Result.Failure<SpentSince>(
                $"Deskbar holds the calls made since {Local(heldSince)} only (the usage reckoning's look-back): ask for a time from then on")
            : new SpentSince(period.At, through, since.HasNoValue, period.Estimated, fiveHour, Parts(board, held, period.At));
    }

    /// <summary>
    /// Where the current five-hour limit window began. From a reading that has not reset yet it is exact: five hours before
    /// its reset. Otherwise it is worked out from the calls, as the account's meter does it: a window opens at the first
    /// call after the last one ended, and lasts five hours. The old reading's reset is such an end, so the chain starts
    /// there; with no reading at all it starts at the earliest call held, which is a guess. It steps on window by window up
    /// to now. No call since the last end means no window is open, and the period starts at that end (SpentSinceCosts.Of moves
    /// it up to the look-back the calls are held from, and it is empty either way). A reading that reset before that
    /// look-back leaves the chain's first windows unseen, so the start is a guess then too, and says so.
    /// </summary>
    public static (DateTimeOffset At, bool Estimated) WindowStart(UsageWindow? fiveHour, DateTimeOffset now, IEnumerable<UsageCall> calls)
    {
        if (fiveHour is { } reading && !reading.ResetBy(now)) return (reading.ResetsAt - UsageReckoning.Window, false);
        var times = calls.Select(c => c.At).Where(at => at <= now).Order().ToArray();
        return (Opened(times, fiveHour?.ResetsAt ?? times.FirstOrDefault(now), now), true);
    }

    // The window open at now: the first call at or after `from` opens one; if it ended before now, the first call after its
    // end opens the next.
    static DateTimeOffset Opened(IReadOnlyList<DateTimeOffset> times, DateTimeOffset from, DateTimeOffset now) =>
        times.Where(at => at >= from).TryFirst().Match(
            first => first + UsageReckoning.Window <= now ? Opened(times, first + UsageReckoning.Window, now) : first,
            () => from);

    /// <summary>
    /// Each session's calls since <paramref name="since"/>, split by the task its session was joined to at each call (or
    /// none), costliest first. A call two sessions list counts for the session whose transcript was created first.
    /// </summary>
    public static IReadOnlyList<SpentPart> Parts(IReadOnlyList<TaskItem> board, IReadOnlyDictionary<string, SessionCalls> held,
        DateTimeOffset since)
    {
        var stints = TaskCosts.StintsOf(board);
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        // Two sessions list the same call only when one is a copy of the other: a fork or a resumed copy repeats its
        // parent's lines with their keys AND their times (measured, TaskCost.cs's header), so the first call's time ties
        // and says nothing. The copy's transcript is made when it is taken, after the parent's, so the older file claims
        // first; the first call and then the id only settle files made at the same moment. Materialised in that order
        // before claiming, whatever the dictionary's order.
        var ordered = held
            .Select(s => (Session: s.Key, s.Value.Project, s.Value.Created,
                Calls: s.Value.Calls.Where(c => c.At >= since).OrderBy(c => c.At).ToArray()))
            .Where(s => s.Calls.Length > 0)
            .OrderBy(s => s.Created).ThenBy(s => s.Calls[0].At).ThenBy(s => s.Session, StringComparer.Ordinal)
            .ToArray();
        var owned = ordered.Select(s => (s.Session, s.Project, Calls: s.Calls.Where(c => claimed.Add(c.Key)).ToArray())).ToArray();
        return owned
            .SelectMany(s => s.Calls
                .GroupBy(c => stints.TryGetValue(s.Session, out var own) ? TaskCosts.OwnerOf(own, c.At) : Maybe<Guid>.None)
                .Select(byTask => Part(s.Session, s.Project, byTask.Key, byTask.ToArray())))
            .OrderByDescending(p => p.Dollars).ThenBy(p => p.Session, StringComparer.Ordinal)
            .ToArray();
    }

    static SpentPart Part(string session, string project, Maybe<Guid> task, IReadOnlyList<UsageCall> calls) =>
        new(session, project, task, calls.Sum(c => c.Input), calls.Sum(c => c.Written), calls.Sum(c => c.Read),
            calls.Sum(c => c.Output), TaskCost.Rounded(calls.Sum(c => c.Dollars)), calls.Count, calls.Min(c => c.At),
            calls.Max(c => c.At));

    /// <summary>
    /// What `task costs --since` takes: a local clock time today ("13:18"; one later than now means yesterday's), a length
    /// back from now in minutes or hours ("90m", "2h"), or a date and time ("2026-12-06T13:18", local unless it carries an
    /// offset, "2026-12-06T09:18Z"). A time after now is refused.
    /// </summary>
    public static Result<DateTimeOffset> ParseSince(string text, DateTimeOffset now, TimeZoneInfo zone)
    {
        var trimmed = (text ?? "").Trim();
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var parsed =
            Regex.Match(trimmed, @"^(\d{1,2}):(\d{2})(?::(\d{2}))?$") is { Success: true } clock
                ? ClockTime(local, int.Parse(clock.Groups[1].Value, CultureInfo.InvariantCulture),
                    int.Parse(clock.Groups[2].Value, CultureInfo.InvariantCulture),
                    clock.Groups[3].Success ? int.Parse(clock.Groups[3].Value, CultureInfo.InvariantCulture) : 0, zone)
                : Regex.Match(trimmed.ToLowerInvariant(), @"^(\d{1,4})\s*([mh])$") is { Success: true } length
                    ? Result.Success(now - (length.Groups[2].Value == "m" ? TimeSpan.FromMinutes(1) : TimeSpan.FromHours(1))
                        * int.Parse(length.Groups[1].Value, CultureInfo.InvariantCulture))
                    : DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
                        // No offset or Z: a time in the zone. With one: the instant it names, read as given (a
                        // DateTime with an offset is turned into the machine's own time, which the zone need not be).
                        ? Result.Success(at.Kind == DateTimeKind.Unspecified
                            ? new DateTimeOffset(at, zone.GetUtcOffset(at))
                            : DateTimeOffset.Parse(trimmed, CultureInfo.InvariantCulture))
                        : Result.Failure<DateTimeOffset>(
                            $"'{text}' is not a time: use a clock time (13:18), a length back (90m, 2h) or a date and time (2026-12-06T13:18)");
        return parsed.Ensure(at => at <= now, $"'{text}' is after now: give a time in the past");
    }

    // Today's hh:mm[:ss] in the zone, or yesterday's when today's is still to come.
    static Result<DateTimeOffset> ClockTime(DateTimeOffset local, int hour, int minute, int second, TimeZoneInfo zone)
    {
        if (hour > 23 || minute > 59 || second > 59) return Result.Failure<DateTimeOffset>($"{hour}:{minute:00}:{second:00} is not a clock time");
        var today = local.Date.AddHours(hour).AddMinutes(minute).AddSeconds(second);
        var day = today > local.DateTime ? today.AddDays(-1) : today;
        return new DateTimeOffset(day, zone.GetUtcOffset(day));
    }

    static string Local(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
}
