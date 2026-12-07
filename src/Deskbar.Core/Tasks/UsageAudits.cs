using System.Globalization;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE USAGE AUDIT'S RULES (Deskbar task 1fa9d1fd, docs/superpowers/specs/2026-12-07-usage-audit-design.md): which range
// an audit covers, where it lands, and the explainer's brief. UsageAudit (UsageAudit.cs) builds the report; the App's
// UsageAuditActions joins these to the board, the transcripts and the sessions.
//
// THE RANGE. The bar's button and a bare `usage audit` take the current five-hour window: from five hours before the
// meter's reset to now. Its right-click "Audit the previous window" and `usage audit previous` take the one before, whose
// reset the usage log's last reading before this window names ("resets 14:10"). `usage audit <from> <to>` takes any two
// times. Without a reading (the meter never read, or the window already reset) the five hours before now stand in, and
// the report says nothing about a whole window's rise.
//
// WHERE IT LANDS. An audit is a task in the "Deskbar" workspace, assigned to the user, titled after its range ("Usage
// audit 20:00 to 01:00"), the table as Deskbar's first line. A second audit of the same window, while its task is still
// open, adds a line to that task instead of a new task, so a busy afternoon leaves one task. The records
// (AppState.UsageAudits) say which task holds which window; they are kept 14 days, as long as the usage log.
//
// THE EXPLAINER. "Explain the last audit" starts a short session on the newest audit's task, through the usage
// investigator's road (its folder, its allow list, its keeper), on Haiku: it reads the table, opens the transcripts of
// the largest avoidable rows, and puts what happened and what to change to the user as a `task ask`, which is also what
// lets the keeper stop it. Its records (AppState.UsageExplainers) are kept apart from the investigations', so an explainer
// never counts as an open investigation that would swallow a real trip.

/// <summary>The range an audit covers. <paramref name="WholeWindow"/>: it is one five-hour window from its start.</summary>
public sealed record AuditRange(DateTimeOffset From, DateTimeOffset To, bool WholeWindow);

/// <summary>
/// An audit on record: the task that holds it and the range it covered, and when it was made. <paramref name="WholeWindow"/>:
/// the range was one whole window (the button, `previous`), so a later audit of the same window may land on its task; a
/// hand-picked range never takes one (review of the branch: `usage audit 14:10 15:00` would have caught the next click).
/// </summary>
public sealed record UsageAuditRecord(Guid TaskId, DateTimeOffset From, DateTimeOffset To, DateTimeOffset At, bool WholeWindow = true);

public static class UsageAudits
{
    /// <summary>How long audit and explainer records are kept: the usage log's own span.</summary>
    public static readonly TimeSpan KeptFor = UsageEvents.KeptFor;

    /// <summary>The explainer's model: Haiku, the cheap pass Petre picked (2026-12-07). No setting until one is asked for.</summary>
    public const string ExplainerModel = "haiku";

    /// <summary>The signal an explainer's record carries (its UsageInvestigation record, kept in AppState.UsageExplainers).</summary>
    public const string ExplainerSignal = "audit-explain";

    /// <summary>Two audits whose ranges start this close cover the same window.</summary>
    public static readonly TimeSpan SameWindow = TimeSpan.FromMinutes(2);

    static readonly Regex ResetsWords = new(@"\(resets (\d{1,2}):(\d{2})", RegexOptions.CultureInvariant);

    /// <summary>The current window as the reading says (see THE RANGE); the five hours before now without one.</summary>
    public static AuditRange Current(UsageWindow? fiveHour, DateTimeOffset now) =>
        fiveHour is { } window && !window.ResetBy(now)
            ? new AuditRange(window.ResetsAt - UsageDigest.Window, now, true)
            : new AuditRange(now - UsageDigest.Window, now, false);

    /// <summary>
    /// The window before <paramref name="current"/>: the last reading before it names its reset ("resets 14:10", local
    /// time), and the window is the five hours before that reset. Without such a reading, the five hours before the
    /// current range stand in.
    /// </summary>
    public static AuditRange Previous(AuditRange current, IReadOnlyList<UsageEvent> events, TimeZoneInfo zone, UsageWindow? fiveHour = null) =>
        // Just after a reset nothing has read the new window yet, so the current range is the five hours before now and the
        // window that just ended is the live reading's own (review of the branch: clicked at 14:30 after a 14:10 reset, the
        // previous window is 09:10 to 14:10, which is exactly the one a person asks about then).
        // Only a reset within the last five hours: a reading from days ago names a window nobody is asking about.
        fiveHour is { } ended && !current.WholeWindow && ended.ResetBy(current.To) && current.To - ended.ResetsAt < UsageDigest.Window
            ? new AuditRange(ended.ResetsAt - UsageDigest.Window, ended.ResetsAt, true)
            : events.Where(e => e.Kind == UsageEventKind.Reading && e.At < current.From)
            .OrderBy(e => e.At)
            .TryLast()
            .Bind(e => ResetOf(e, zone))
            .Where(reset => reset <= current.From + SameWindow)
            .Match(reset => new AuditRange(reset - UsageDigest.Window, reset, true),
                () => new AuditRange(current.From - UsageDigest.Window, current.From, false));

    /// <summary>
    /// The reset a reading's line names: its local "HH:mm" on the reading's own day, or the next day when that time has
    /// already passed (a window read at 23:00 resets at 01:00). None for a line without one.
    /// </summary>
    public static Maybe<DateTimeOffset> ResetOf(UsageEvent reading, TimeZoneInfo zone)
    {
        var match = ResetsWords.Match(reading.Text);
        if (!match.Success) return Maybe<DateTimeOffset>.None;
        var local = TimeZoneInfo.ConvertTime(reading.At, zone);
        var clock = new TimeSpan(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), 0);
        var sameDay = local.Date + clock;
        var day = sameDay < local.DateTime.AddMinutes(-1) ? sameDay.AddDays(1) : sameDay;
        return Maybe.From(new DateTimeOffset(day, zone.GetUtcOffset(day)));
    }

    /// <summary>
    /// The range `usage audit` asks for (after any --explain is taken out): nothing for the current window, "previous" for
    /// the one before, two local times today ("16:00 21:00"; a start later than the end is yesterday's), or two dates and
    /// times ("2026-12-01 16:00 2026-12-01 21:00").
    /// </summary>
    public static Result<AuditRange> Parse(IReadOnlyList<string> words, AuditRange current, Func<AuditRange> previous, DateTimeOffset now,
        TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        Maybe<DateTimeOffset> At(DateTime when) => Maybe.From(new DateTimeOffset(when, zone.GetUtcOffset(when)));
        Maybe<TimeSpan> Clock(string word) =>
            TimeSpan.TryParseExact(word, @"h\:mm", CultureInfo.InvariantCulture, out var clock) && clock < TimeSpan.FromDays(1)
                ? Maybe.From(clock) : Maybe<TimeSpan>.None;
        Maybe<DateTime> Day(string word) =>
            DateTime.TryParseExact(word, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? Maybe.From(day) : Maybe<DateTime>.None;
        Result<AuditRange> Between(Maybe<DateTimeOffset> from, Maybe<DateTimeOffset> to) =>
            from.HasValue && to.HasValue
                ? from.Value >= to.Value ? Result.Failure<AuditRange>("The range's start must come before its end.")
                : from.Value >= now ? Result.Failure<AuditRange>("The range starts after now, so there is nothing in it yet.")
                : Result.Success(new AuditRange(from.Value, to.Value > now ? now : to.Value, false))
                : Result.Failure<AuditRange>(Usage);

        return words switch
        {
            [] => Result.Success(current),
            [var word] when word.Equals("previous", StringComparison.OrdinalIgnoreCase) => Result.Success(previous()),
            [var from, var to] when Clock(from) is { HasValue: true } f && Clock(to) is { HasValue: true } t =>
                Between(At(local.Date + f.Value - (f.Value > t.Value ? TimeSpan.FromDays(1) : TimeSpan.Zero)), At(local.Date + t.Value)),
            [var fromDay, var from, var toDay, var to] when Day(fromDay) is { HasValue: true } fd && Clock(from) is { HasValue: true } f
                && Day(toDay) is { HasValue: true } td && Clock(to) is { HasValue: true } t =>
                Between(At(fd.Value + f.Value), At(td.Value + t.Value)),
            _ => Result.Failure<AuditRange>(Usage),
        };
    }

    /// <summary>What `usage audit` takes, for a refusal.</summary>
    public const string Usage =
        "usage audit [previous | <from> <to> | <yyyy-MM-dd> <from> <yyyy-MM-dd> <to>] [--explain]: times are local, HH:mm";

    /// <summary>
    /// The audit task's title: "Usage audit 20:00 to 01:00" (local times), with the start's date before it when the range
    /// began on another day than today ("Usage audit 12-01 16:00 to 21:00").
    /// </summary>
    public static string Title(AuditRange range, DateTimeOffset now, TimeZoneInfo zone)
    {
        var from = TimeZoneInfo.ConvertTime(range.From, zone);
        var to = TimeZoneInfo.ConvertTime(range.To, zone);
        var day = from.Date == TimeZoneInfo.ConvertTime(now, zone).Date ? "" : from.ToString("MM-dd ", CultureInfo.InvariantCulture);
        return $"Usage audit {day}{from.ToString("HH':'mm", CultureInfo.InvariantCulture)} to {to.ToString("HH':'mm", CultureInfo.InvariantCulture)}";
    }

    /// <summary>The records younger than KeptFor.</summary>
    public static IReadOnlyList<UsageAuditRecord> Kept(IReadOnlyList<UsageAuditRecord> past, DateTimeOffset now) =>
        past.Where(p => now - p.At < KeptFor).ToList();

    /// <summary>
    /// The open task that already holds an audit of the same window (see WHERE IT LANDS); none when there is no such
    /// record, or its task is gone, done or closed. Only a whole window is matched: two hand-picked ranges are two audits.
    /// </summary>
    public static Maybe<Guid> SameWindowTask(IReadOnlyList<UsageAuditRecord> past, TaskBoard board, AuditRange range) =>
        range.WholeWindow
            ? past.Where(p => p.WholeWindow && (p.From - range.From).Duration() < SameWindow)
                .OrderByDescending(p => p.At)
                .Select(p => p.TaskId)
                .Where(id => board.Tasks.Any(t => t.Id == id && t.Status is not (TaskStatus.Done or TaskStatus.Closed)))
                .TryFirst()
            : Maybe<Guid>.None;

    /// <summary>The newest audit whose task is still on the board, for "Explain the last audit"; none without one.</summary>
    public static Maybe<Guid> Newest(IReadOnlyList<UsageAuditRecord> past, TaskBoard board) =>
        past.OrderByDescending(p => p.At).Select(p => p.TaskId).Where(id => board.Tasks.Any(t => t.Id == id)).TryFirst();

    /// <summary>
    /// The explainer's brief, its first message (see THE EXPLAINER): where the table is, what to read and how cheaply,
    /// the one ending, and what it must never do. <paramref name="shim"/> is the shim's path as the session must type it.
    /// </summary>
    public static string ExplainerBrief(TaskItem task, string shim) =>
        string.Join("\n",
        new[]
        {
            $"Deskbar usage audit, task {task.Id.ToString()[..8]} \"{task.Title}\". You are Deskbar's usage explainer: the audit's table is "
            + "Deskbar's newest line on that task, and you explain it to the user in plain words.",
            $"Call the Deskbar shim exactly as written here (full path, forward slashes, any quotes kept), never a variable: {shim}. "
            + "Pass --session <your session id> (from the SessionStart line) to every task command.",
            "",
            $"1. Read the table with `{shim} task show {task.Id.ToString()[..8]}`. It is code, not a guess: points by cause and by task, "
            + "Deskbar's own against the user's, the avoidable list, and a line each on keep-warm, compaction and the pace.",
            "2. Open the transcripts of at most the three largest avoidable rows, only their tails (Read with an offset near the end, "
            + "about 150 lines), to see why each happened: what woke the session, whether it did any work, why the cache was cold.",
            $"3. Then `{shim} task ask - --session <id>` with, on stdin, at most ten short lines: where the points went, what was "
            + "avoidable and why, and what to change. Then a line --options and at most three options for the user, for example "
            + "\"add a task to fix the keep-warm gap\", ending with \"nothing to do\".",
            "4. Then stop.",
            "",
            "Never stop, resume or message another session, change a setting, edit a file, touch git, or change any task but your own. "
            + $"When the user answers, do exactly what they chose if it is adding a backlog task with your findings (`{shim} task add - --session <id>`, "
            + "a short title on stdin and the findings below a blank line); for \"nothing to do\" run "
            + $"`{shim} task done --session <id>`. Anything else, hand back to them with task ask.",
        });
}
