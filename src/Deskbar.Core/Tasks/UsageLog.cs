using System.Collections.Immutable;
using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE USAGE LOG (Deskbar task 3206e543, docs/superpowers/specs/2026-12-01-usage-log-design.md). Petre: "usage and
// throttling needs to have a log, so i can clearly see what happened, when, why". On 2026-11-30 the bar said "Waits to
// resume: usage held until 20:36" and "14/6", and neither could be explained from anything he could read: the hold's end
// had moved forward on every 30-second check while fast burn stayed tripped, and the manager had started 24 tasks past the
// pace with `task start --anyway`. Only the trace knew, and the trace is off by default and half a gigabyte.
//
// So every usage and throttling decision writes one plain line here: a reading, a pace change, an alarm trip, the hold
// (start, end moved, end), a task held back and let go (read from Deskbar's status lines, UsageWaits below), a message of
// Deskbar's held for a slot and let go, a start past the pace, a keep-warm ping, a compaction and every wake. Each line
// says what happened and why in words, with the task's title, so it reads alone. `deskbar.cmd usage log` prints it.
//
// The file is the wake ledger's pattern (WakeLog): kept 14 days in memory and in `usage.log` in the state folder, one
// line per event, appended as they come and rewritten only to drop old lines. Always on: it is small (a few thousand
// lines a day) and the point is to have it after the fact. A file that cannot be written costs the record, never the
// decision being recorded.

/// <summary>What kind of usage or throttling event a log line records (see the table in the design).</summary>
public enum UsageEventKind
{
    /// <summary>The meter read a new five-hour or week figure.</summary>
    Reading,
    /// <summary>The usage pace, or its mode, changed.</summary>
    Pace,
    /// <summary>A usage alarm signal tripped.</summary>
    Alarm,
    /// <summary>The alarm's hold started, took a signal, moved its end, or ended.</summary>
    Hold,
    /// <summary>A task got one of Deskbar's waiting lines (queued, reserve, limit, held by you, machine busy).</summary>
    Waits,
    /// <summary>That waiting line left the task.</summary>
    Goes,
    /// <summary>One of Deskbar's own messages was held for a slot, let go, or dropped while held.</summary>
    Message,
    /// <summary>A task was started past the pace with Start anyway.</summary>
    Anyway,
    /// <summary>A keep-warm ping went, or its cost became known.</summary>
    KeepWarm,
    /// <summary>A session was compacted before its resume.</summary>
    Compact,
    /// <summary>A wake the wake ledger recorded.</summary>
    Wake,
}

/// <summary>One line of the usage log: when, what kind, the task it is about (none for the manager or the window), and the words.</summary>
public sealed record UsageEvent(DateTimeOffset At, UsageEventKind Kind, Maybe<Guid> TaskId, string Text);

/// <summary>The pure half of the usage log: kinds' names, the file's line format, pruning, filters, and the words of every event.</summary>
public static class UsageEvents
{
    /// <summary>How long lines are kept.</summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(14);

    /// <summary>How far back `usage log` reads when no --since is given.</summary>
    public static readonly TimeSpan DefaultSince = TimeSpan.FromHours(2);

    // One name per kind; the file and the command use these, never the enum's numbers, so reordering the enum never
    // changes what an old line means.
    static readonly ImmutableDictionary<UsageEventKind, string> Names = new Dictionary<UsageEventKind, string>
    {
        [UsageEventKind.Reading] = "reading",
        [UsageEventKind.Pace] = "pace",
        [UsageEventKind.Alarm] = "alarm",
        [UsageEventKind.Hold] = "hold",
        [UsageEventKind.Waits] = "waits",
        [UsageEventKind.Goes] = "goes",
        [UsageEventKind.Message] = "message",
        [UsageEventKind.Anyway] = "anyway",
        [UsageEventKind.KeepWarm] = "keep-warm",
        [UsageEventKind.Compact] = "compact",
        [UsageEventKind.Wake] = "wake",
    }.ToImmutableDictionary();

    static readonly ImmutableDictionary<string, UsageEventKind> ByName =
        Names.ToImmutableDictionary(pair => pair.Value, pair => pair.Key, StringComparer.OrdinalIgnoreCase);

    /// <summary>The kind's name, as the file and `usage log` write it ("keep-warm").</summary>
    public static string Name(UsageEventKind kind) => Names[kind];

    /// <summary>The kind a name stands for; none for a name this build does not know.</summary>
    public static Maybe<UsageEventKind> KindNamed(string name) =>
        ByName.TryGetValue(name, out var kind) ? Maybe.From(kind) : Maybe<UsageEventKind>.None;

    /// <summary>Every kind's name, for the command's usage text.</summary>
    public static IReadOnlyList<string> KindNames => Names.Values.Order(StringComparer.Ordinal).ToList();

    // THE FILE'S LINE: the time (UTC, round trip), the kind's name, the task ("-" for none) and the words, separated by
    // tabs. The words are cleaned of tabs and line breaks (Clean), so no field can hold the separator.
    const char Separator = '\t';

    /// <summary>Words fit for one field of one line: tabs and line breaks become spaces, runs of spaces one.</summary>
    public static string Clean(string text) =>
        string.Join(' ', text.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

    /// <summary>One event as a line of the file (no line ending).</summary>
    public static string Line(UsageEvent entry) =>
        string.Join(Separator,
            entry.At.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            Name(entry.Kind),
            entry.TaskId.Map(id => id.ToString("D")).GetValueOrDefault("-"),
            Clean(entry.Text));

    /// <summary>
    /// The event a line of the file holds; none for a line that is not one (cut short by a crash, edited by hand, or a
    /// kind a later build added). Such a line is skipped, never fatal.
    /// </summary>
    public static Maybe<UsageEvent> Parse(string line) =>
        line.Split(Separator) is [var at, var kind, var task, var text]
        && DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when)
        && (task == "-" || Guid.TryParse(task, out _))
            ? KindNamed(kind).Map(known => new UsageEvent(when, known,
                task == "-" ? Maybe<Guid>.None : Maybe.From(Guid.Parse(task)), text))
            : Maybe<UsageEvent>.None;

    /// <summary>The events of the file's lines, the ones that cannot be read left out.</summary>
    public static IReadOnlyList<UsageEvent> Read(IEnumerable<string> lines) =>
        lines.Select(Parse).Where(entry => entry.HasValue).Select(entry => entry.Value).ToList();

    /// <summary>The events still kept at <paramref name="now"/>.</summary>
    public static IReadOnlyList<UsageEvent> Kept(IEnumerable<UsageEvent> events, DateTimeOffset now) =>
        events.Where(entry => now - entry.At < KeptFor).ToList();

    /// <summary>
    /// What `usage log` prints: the events since <paramref name="from"/>, of one task and one kind when given, oldest
    /// first (by time, since a wake is recorded at the moment it was issued and can arrive late).
    /// </summary>
    public static IReadOnlyList<UsageEvent> Select(IEnumerable<UsageEvent> events, DateTimeOffset from, Maybe<Guid> task,
        Maybe<UsageEventKind> kind) =>
        events
            .Where(entry => entry.At >= from
                && task.Map(id => entry.TaskId == Maybe.From(id)).GetValueOrDefault(true)
                && kind.Map(k => entry.Kind == k).GetValueOrDefault(true))
            .OrderBy(entry => entry.At)
            .ToList();

    /// <summary>
    /// `--since`'s span: a number and a unit, m, h or d ("30m", "2h", "1d"). A bare number is minutes. Anything past
    /// KeptFor is KeptFor, since nothing older is kept, and so "1000000d" cannot overflow a TimeSpan or a date (review
    /// of PR 1).
    /// </summary>
    public static Result<TimeSpan> Span(string text) =>
        text.Trim().ToLowerInvariant() is var t && t.Length > 0
        && double.TryParse(t.TrimEnd('m', 'h', 'd'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
        && number > 0 && double.IsFinite(number)
            ? Result.Success(TimeSpan.FromMinutes(Math.Min(KeptFor.TotalMinutes, number * t[^1] switch
            {
                'h' => 60,
                'd' => 24 * 60,
                _ => 1,
            })))
            : Result.Failure<TimeSpan>($"--since takes a span such as 30m, 2h or 1d, not \"{text}\".");

    /// <summary>
    /// One event as `usage log` prints it: the local time to the second, the kind padded to a column, the words. A day
    /// other than today's is named before the time, so a `--since 2d` listing does not read as one day.
    /// </summary>
    public static string Show(UsageEvent entry, DateTimeOffset now, TimeZoneInfo zone)
    {
        var at = TimeZoneInfo.ConvertTime(entry.At, zone);
        var day = at.Date == TimeZoneInfo.ConvertTime(now, zone).Date ? "" : at.ToString("ddd d MMM ", CultureInfo.InvariantCulture);
        return $"{day}{at.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}  {Name(entry.Kind),-9}  {entry.Text}";
    }

    // --- words, one helper per event --------------------------------------------------------------------------------

    static string Clock(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether a reading is worth a line: the first one, a window reset, or a whole percent of either window moved. The
    /// meter reads every minute while sessions run, and a line a minute that says the same would bury the rest.
    /// </summary>
    public static bool ReadingMoved(UsageReading? before, UsageReading now) =>
        before is null
        || before.FiveHour?.Percent != now.FiveHour?.Percent
        || before.SevenDay?.Percent != now.SevenDay?.Percent
        || before.FiveHour?.ResetsAt != now.FiveHour?.ResetsAt
        || before.FiveHour?.Allows != now.FiveHour?.Allows;

    /// <summary>"Read 26% of the five-hour window (resets 00:50), week 67%; reckoned 27.1%".</summary>
    public static string Reading(UsageReading reading, double? reckoned, TimeZoneInfo zone) =>
        "Read "
        + (reading.FiveHour is { } five
            ? $"{five.Percent}% of the five-hour window (resets {Clock(five.ResetsAt, zone)}{(five.Allows ? "" : ", the limit holds")})"
            : "no five-hour figure")
        + (reading.SevenDay is { } week ? $", week {week.Percent}%" : "")
        + (reckoned is { } r ? Inv($"; reckoned {r:0.0}%") : "");

    /// <summary>"Pace 2 to 1 of 6: 58 points left ..." or "Pace 0 of 6, held: the usage alarm holds ...".</summary>
    public static string Pace(Maybe<PaceDecision> before, PaceDecision next) =>
        (before.HasValue && before.Value.Pace != next.Pace ? $"Pace {before.Value.Pace} to {next.Pace} of {next.Max}" : $"Pace {next.Pace} of {next.Max}")
        + next.Mode switch
        {
            PaceMode.Held => ", held: ",
            PaceMode.Busy => ", machine busy: ",
            PaceMode.Reserve => ", inside the reserve: ",
            PaceMode.WeekReserve => ", inside the week reserve: ",
            _ => ": ",
        }
        + next.Why;

    /// <summary>"Usage alarm: fast-burn, 15.1 points in 15 minutes".</summary>
    public static string Trip(UsageTrip trip) => $"Usage alarm: {trip.Signal}, {trip.Summary}";

    // The hold's signals in words, for its lines and for the waiting line (UsagePace.QueuedReason).
    static string Signals(UsageHold hold) => string.Join(", ", hold.Trips.Select(trip => trip.Signal));

    /// <summary>The hold starts or takes another signal.</summary>
    public static string HoldStarted(Maybe<UsageHold> before, UsageHold hold, TimeZoneInfo zone) =>
        (before.HasValue ? $"Hold now also for {string.Join(", ", hold.Trips.Select(t => t.Signal).Except(before.Value.Trips.Select(t => t.Signal)))}" : $"Hold on for {Signals(hold)}")
        + $": Deskbar's own starts, resumes and messages wait until {Clock(hold.EndsAt, zone)}. "
        + $"It lets go {UsageHold.QuietFor.TotalMinutes:0} minutes after the last trip, later if a hold signal stays tripped, "
        // Early limit lets go sooner, on the first reading that shows the limit back (UsageHold.LimitsBack, task baf83d68).
        + (hold.ForEarlyLimit ? "sooner once a reading shows the limit back, " : "")
        + "or now with usage-hold off";

    /// <summary>How far the hold's end must move past the end last logged before it is logged again.</summary>
    public static readonly TimeSpan HoldMoveLogged = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether the hold's end is logged again at this check: once it moved HoldMoveLogged or more past the end last
    /// logged, and once more when it stops moving (no hold signal tripped at this check, so LastTripped is older than
    /// <paramref name="now"/>) at an end the log has not said. Without the second, an end that crept from 20:32 to 20:36
    /// and stopped left the log at 20:32 while the bar said 20:36 (review of PR 1).
    /// </summary>
    public static bool HoldMoved(DateTimeOffset logged, UsageHold hold, DateTimeOffset now) =>
        hold.EndsAt - logged >= HoldMoveLogged || (hold.EndsAt != logged && hold.LastTripped < now);

    /// <summary>"Hold moved to 20:36: reload-storm last tripped at 20:06".</summary>
    public static string HoldMovedTo(UsageHold hold, TimeZoneInfo zone) =>
        $"Hold moved to {Clock(hold.EndsAt, zone)}: {Signals(hold)} last tripped at {Clock(hold.LastTripped, zone)}, "
        + $"and it lets go {UsageHold.QuietFor.TotalMinutes:0} minutes after the last trip";

    /// <summary>The hold ends, by itself or let go; how long it held, from its first trip.</summary>
    public static string HoldEnded(UsageHold hold, string how, DateTimeOffset now, TimeZoneInfo zone) =>
        $"Hold off ({how}): it held for {Signals(hold)} from {Clock(hold.Trips.Min(t => t.At), zone)}, "
        + $"last tripped at {Clock(hold.LastTripped, zone)}, {Math.Max(0, (now - hold.Trips.Min(t => t.At)).TotalMinutes):0} minutes in all";

    /// <summary>"The manager's comment to Search number lookup waits for a free slot under the usage pace (3 messages wait)".</summary>
    public static string MessageHeld(string what, string title, int waiting) =>
        $"{Capital(what)} to {title} waits for a free slot under the usage pace ({waiting} {(waiting == 1 ? "message waits" : "messages wait")})";

    /// <summary>
    /// "A watch nudge to Search number lookup waits: the five-hour window is at 88% and a cold session's wake costs about
    /// 1.2 points, so it waits for the reset below 85%" (task 7b445bda, UsagePace.ColdWakeHeld).
    /// </summary>
    public static string MessageHeldCold(string what, string title, string why) =>
        $"{Capital(what)} to {title} waits: {why}";

    /// <summary>"The manager's comment to Search number lookup goes after 12 min, a slot is free".</summary>
    public static string MessageGoes(string what, string title, TimeSpan waited) =>
        $"{Capital(what)} to {title} goes after {Minutes(waited)}, a slot is free";

    /// <summary>
    /// "A watch nudge to Search number lookup goes after 9 min into the turn its session is in" (Deskbar-reports #20): a held
    /// message whose session is working already goes without a slot, read at that turn's end.
    /// </summary>
    public static string MessageGoesIntoTurn(string what, string title, TimeSpan waited) =>
        $"{Capital(what)} to {title} goes after {Minutes(waited)} into the turn its session is in";

    /// <summary>"The manager's comment to Search waits for you: you held the task, and it goes once you start it anyway or comment".</summary>
    public static string MessageHeldByYou(string what, string title) =>
        $"{Capital(what)} to {title} waits for you: you held the task, and it goes once you start it anyway or comment";

    /// <summary>A message let go for a slot found it taken when its turn came, and waits again in its old place.</summary>
    public static string MessageHeldAgain(string what, string title) =>
        $"{Capital(what)} to {title} waits again: the slot it went for was taken by the time its turn came";

    /// <summary>A held message dropped, and why ("no longer due", "its task closed").</summary>
    public static string MessageDropped(string what, string title, TimeSpan waited, string why) =>
        $"{Capital(what)} to {title} dropped after {Minutes(waited)} waiting: {why}";

    /// <summary>"Started anyway, past the pace (pace 0 of 6, held): Chat live progress; its session is asked to carry on".</summary>
    public static string StartedAnyway(string title, string road, PaceDecision pace) =>
        $"Started anyway, past the pace ({PaceShort(pace)}): {title}; {road}";

    // The pace in a few words: "pace 1 of 6", "pace 0 of 6, held (fast-burn)".
    static string PaceShort(PaceDecision pace) =>
        $"pace {pace.Pace} of {pace.Max}" + pace.Mode switch
        {
            PaceMode.Held => ", held",
            PaceMode.Busy => ", machine busy",
            PaceMode.Reserve => ", reserve",
            PaceMode.WeekReserve => ", week reserve",
            _ => "",
        };

    /// <summary>A keep-warm ping went, counted at its estimate until its reply is read.</summary>
    public static string KeepWarmSent(string title, double points) =>
        Inv($"Keep-warm ping to {title}, its cache would go cold otherwise: about {points:0.0#} points until its reply is read");

    /// <summary>A keep-warm ping's reply was read: what it cost, and whether it missed the cache.</summary>
    public static string KeepWarmCost(string title, long read, long written, long prompt, double points, bool missed) =>
        Inv($"Keep-warm ping to {title} cost {points:0.0#} points: read {read}, wrote {written} of {prompt} tokens")
        + (missed ? "; it MISSED the cache, so the task is left cold until its next real turn" : "");

    /// <summary>"Compacted Subtask mark tiles: compacted before its resume, 412000 to 38000 tokens".</summary>
    public static string Compacted(string title, string what) => $"{title}: {what}";

    /// <summary>"Woke Chat live progress: user-comment".</summary>
    public static string Woke(string title, WakeReason reason) => $"Woke {title}: {WakeLedger.Name(reason)}";

    static string Capital(string what) => what.Length == 0 ? what : char.ToUpperInvariant(what[0]) + what[1..];

    static string Minutes(TimeSpan span) => span.TotalMinutes < 1 ? "under a minute" : Inv($"{span.TotalMinutes:0} min");
}

// TASKS HELD BACK, AND LET GO (the design's `waits` and `goes`). Every road that holds a task back writes one of a few
// Deskbar status lines, so instead of wiring each road, each session poll hands the open tasks' lines here and gets the
// changes back. A task whose line starts with one of the prefixes waits; when its line no longer does, it goes. A line
// that changes only in its words (the pace's "allows 1 session now" becoming "allows 2") is not logged again, since the
// pace change is its own event; a line that changes prefix (held by the alarm, then stopped at the reserve) is.

/// <summary>A task waiting under one of Deskbar's lines: which prefix, the full line, and since when.</summary>
public sealed record UsageWait(string Prefix, string Line, string Title, DateTimeOffset Since);

/// <summary>The pure diff behind the log's `waits` and `goes` lines.</summary>
public static class UsageWaits
{
    /// <summary>
    /// The waits after this poll and the events for what changed. <paramref name="lines"/>: every open task's status
    /// line and title. A task gone from it (closed, deleted) goes too.
    /// </summary>
    public static (ImmutableDictionary<Guid, UsageWait> After, IReadOnlyList<UsageEvent> Events) Step(
        ImmutableDictionary<Guid, UsageWait> before, IReadOnlyDictionary<Guid, (string Line, string Title)> lines,
        IReadOnlyList<string> prefixes, DateTimeOffset now)
    {
        Maybe<string> PrefixOf(string line) => prefixes.TryFirst(prefix => line.StartsWith(prefix, StringComparison.Ordinal));
        var waiting = lines
            .Select(pair => (Id: pair.Key, pair.Value.Line, pair.Value.Title, Prefix: PrefixOf(pair.Value.Line)))
            .Where(item => item.Prefix.HasValue)
            .ToList();
        var started = waiting
            .Where(item => !before.TryGetValue(item.Id, out var was) || was.Prefix != item.Prefix.Value)
            .Select(item => (item.Id, Wait: new UsageWait(item.Prefix.Value, item.Line, item.Title, now)))
            .ToList();
        var stillWaiting = waiting.Select(item => item.Id).ToHashSet();
        var went = before.Where(pair => !stillWaiting.Contains(pair.Key)).ToList();
        // A changed prefix ends the old wait and starts the new one; the old one gets no "goes" line, the new "waits"
        // line says where it is now.
        var events = went
            .Select(pair => new UsageEvent(now, UsageEventKind.Goes, Maybe.From(pair.Key),
                $"{(lines.TryGetValue(pair.Key, out var line) ? line.Title : pair.Value.Title)} goes after {Minutes(now - pair.Value.Since)} waiting ({pair.Value.Line})"))
            .Concat(started.Select(item => new UsageEvent(now, UsageEventKind.Waits, Maybe.From(item.Id), $"{item.Wait.Title} waits: {item.Wait.Line}")))
            .ToList();
        var after = before
            .RemoveRange(went.Select(pair => pair.Key))
            .SetItems(started.Select(item => KeyValuePair.Create(item.Id, item.Wait)));
        return (after, events);
    }

    /// <summary>
    /// The waits read at Deskbar's first poll, each dated from the task's last "waits" line in the log when no "goes" line
    /// followed it: the wait began before the restart, and its "goes" line should say the whole of it.
    /// </summary>
    public static ImmutableDictionary<Guid, UsageWait> Seeded(ImmutableDictionary<Guid, UsageWait> waits, IReadOnlyList<UsageEvent> logged) =>
        waits.ToImmutableDictionary(pair => pair.Key, pair => logged
            .Where(entry => entry.TaskId == Maybe.From(pair.Key) && entry.Kind is UsageEventKind.Waits or UsageEventKind.Goes)
            .TryLast()
            .Where(last => last.Kind == UsageEventKind.Waits && last.At < pair.Value.Since)
            .Map(last => pair.Value with { Since = last.At })
            .GetValueOrDefault(pair.Value));

    static string Minutes(TimeSpan span) =>
        span.TotalMinutes < 1 ? "under a minute" : span.ToString(span.TotalHours >= 1 ? @"h\h\ mm\m" : @"m\ \m\i\n", CultureInfo.InvariantCulture);
}

/// <summary>
/// The usage log as Deskbar keeps it: the last 14 days of events in memory and in one file, one line each, appended as
/// they come and rewritten only to drop the old ones (at start, then about once a day). Safe to call from any thread. A
/// file that cannot be read or written costs the record, never the decision: the failure is traced and the line stays
/// in memory.
/// </summary>
public sealed class UsageLog
{
    /// <summary>The file's name in the state folder.</summary>
    public const string FileName = "usage.log";

    readonly string path;
    readonly Func<DateTimeOffset> now;
    readonly Action<string>? trace;
    readonly object gate = new();
    ImmutableList<UsageEvent> events;
    DateTimeOffset pruned;

    public UsageLog(string path, Func<DateTimeOffset> now, Action<string>? trace = null)
    {
        this.path = path;
        this.now = now;
        this.trace = trace;
        var read = Result.Try(() => File.Exists(path) ? File.ReadAllLines(path) : [])
            .TapError(e => trace?.Invoke($"usage log: {path} could not be read, the log starts empty: {e}"))
            .GetValueOrDefault([]);
        events = UsageEvents.Kept(UsageEvents.Read(read), now()).ToImmutableList();
        if (events.Count != read.Length) Rewrite();
        pruned = now();
    }

    /// <summary>The events kept now, in the order they were written.</summary>
    public IReadOnlyList<UsageEvent> Events
    {
        get { lock (gate) return events; }
    }

    /// <summary>One event now, about a task or not.</summary>
    public void Record(UsageEventKind kind, Maybe<Guid> taskId, string text) => Record(new UsageEvent(now(), kind, taskId, text));

    /// <summary>One event, added to memory and to the file, and traced.</summary>
    public void Record(UsageEvent entry)
    {
        var clean = entry with { Text = UsageEvents.Clean(entry.Text) };
        trace?.Invoke($"usage log: {UsageEvents.Name(clean.Kind)} {clean.Text}");
        lock (gate)
        {
            events = events.Add(clean);
            if (now() - pruned >= TimeSpan.FromDays(1))
            {
                events = UsageEvents.Kept(events, now()).ToImmutableList();
                pruned = now();
                Rewrite();
                return;
            }
            Result.Try(() =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.AppendAllText(path, UsageEvents.Line(clean) + "\n");
                })
                .TapError(e => trace?.Invoke($"usage log: {path} could not be appended to: {e}"));
        }
    }

    // The whole file written again from memory, through a temporary file so a crash mid-write leaves the old one whole.
    void Rewrite() =>
        Result.Try(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temporary = path + ".tmp";
                File.WriteAllLines(temporary, events.Select(UsageEvents.Line));
                File.Move(temporary, path, overwrite: true);
            })
            .TapError(e => trace?.Invoke($"usage log: {path} could not be rewritten: {e}"));
}
