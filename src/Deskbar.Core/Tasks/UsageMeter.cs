using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE USAGE METER (step 1 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md, Deskbar task 10bde425; it also
// answers task a5ec9e35, "Show current usage limits"). Petre: "be mindful of the usage limits with each session".
//
// WHERE THE NUMBERS COME FROM, measured on Petre's machine on 2026-11-29 (Claude Code 2.1.332). The usage limit probe
// (UsageLimitProbe), run with `--output-format stream-json --verbose`, prints one JSON object per line, and one of them,
// before the result, is the account's own meter:
//   {"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":1795954200,"rateLimitType":"five_hour",
//    "overageStatus":"rejected",...,"unifiedWindows":{
//      "five_hour":{"utilization":0.25,"resetsAt":1795954200,"status":"allowed"},
//      "seven_day":{"utilization":0.04,"resetsAt":1796425200,"status":"allowed"}}},"session_id":"..."}
// utilization is a fraction of the window used (resolution one percent), resetsAt is unix seconds. It counts every use
// of the account, claude.ai chat and other machines included, which no transcript on this PC can see; that is why it is
// read rather than worked out.
//
// WHAT IT PRINTS WHILE THE LIMIT HOLDS IS NOT MEASURED YET (the design's step 1 measures it on the next limit hit). Parse
// is lenient for it: a window missing from unifiedWindows keeps its last reading (Merge), and an event with no
// unifiedWindows at all still gives the one window its top-level rateLimitType names, when it says that window refused
// (counted as 100% used) or carries a utilization of its own. ClaudeSessions writes the whole event line to the trace
// whenever a window is not "allowed", so the refused shape is on record the first time it happens.
//
// WHEN IT READS (Due), from the design's list. Each reading is a Haiku request of about $0.0006, so the meter reads only
// while there is something to know it for:
//   * once when Deskbar starts;
//   * every 3 minutes while work waits for a slot (a queued start or resume), or a session stopped for the usage limits
//     waits for them to allow work again (the reserve stop's Line, a hold until the limits are back, a carry-on not yet
//     delivered; task baf83d68). Petre switches accounts or resets the limits by hand, and with every session stopped
//     and nothing running nothing else would read, so the old account's figure would stand until its window reset;
//   * every minute while any Claude session runs, the manager included. It was 10 minutes until 2026-11-29, when the
//     window climbed about a point a minute (75% to 88% in 14 minutes) and Petre asked to read more often even when
//     usage is low, "just so it doesn't run away", then "read every minute": a 10-minute gap could hide 10 points.
//     About 60 readings an hour, under 4 cents;
//   * while the five-hour window is above 85% but still allows requests (and something runs or waits), every 20
//     seconds (HighTiers; a refused window is on the limit, and the limit-wait probe below sets that pace). Petre,
//     2026-11-29 (task a7604100), after the window ran from 75% to 99% between two readings: "read every 1 minute
//     after 80 and every 20 seconds after 85". Due is asked on ClaudeSessions' 15-second poll, so the 20 seconds land
//     every second poll, about every 30 seconds, about $0.07 an hour at $0.0006 a reading. The table held a 1-minute
//     tier above 80% and a 3-minute one above 60% until the running pace became a minute the same day: the window
//     only climbs while something runs, and then the meter reads every minute anyway;
//   * right after a window's reset time passes (and something runs or waits);
//   * every 5 minutes while a limit-stopped session waits for a lift, whether or not anything runs (the probe's old job,
//     UsageLimitProbe.ProbeEvery).
// When nothing runs and nothing waits it does not read, which also matters because a request starts a new five-hour
// window: a reading at a quiet moment would move the next reset earlier for no gain. The intervals count from the last
// ATTEMPT, not the last good reading, so a probe that keeps failing is retried at the same pace and never every poll.
//
// THE LINE (Line), the bar's faint usage line from task a5ec9e35: "5h 44% · 4h33m" on the left and "week 7%" on
// the right. Step 3 of the design adds "pace 3 of 5" to it. A window whose reset time has passed shows 0% with no reset
// time: nothing has been read since, and nothing on this machine ran (or the meter would have read right after the
// reset), so 0% is what is known.
//
// TIME TO THE RESET (task 05fc0803). The line says how long is left until the five-hour window resets, hours and
// minutes with no space: "5h 54% · 2h42m", "33m" under an hour, "limit for 2h42m" while the window refuses. It said
// "resets in 2h42m" until task d31fbcb1: with the session stepper beside it the bar trimmed the line to "5h 74% · res...",
// so the countdown itself never showed. The words went, the time stayed; the tooltip still says it is the time to the
// reset, and "limit for" stays because a refused window is a different state worth naming. The minutes are rounded UP, so the line never says "0m" while the window is still open. Petre: "reset time is
// the previous time, i want the next reset", then "or just say time remaining until reset in 5h3m format". Before it the
// line read "reset 14:10, 2.3h ago · resets 19:10" (WHEN THE WINDOW BEGAN below): the bar clips the line at its right
// edge, which cut the coming reset off and left only the start, a past time that read like the next reset. The App works
// the line out again once a minute, so the countdown moves between readings.
//
// WHEN THE WINDOW BEGAN (task c99f6e07, Petre: "add when it was reset, hours since"). The TOOLTIP says when the current
// five-hour window began and how long ago ("It began at 14:10, 2.3h ago."); it was on the line itself until task
// 05fc0803 replaced it with the time to the reset, which says the same thing from the other end. The event carries no start,
// so it is worked out as the reset time less five hours (UsageReckoning.Window, which the reckoning already uses for the
// same start): the window runs five hours from the request that opened it. That start is not measured; it is the
// window's length taken back from the reset the server names. It is when THIS window began, which can be later than the
// last window's reset when nothing ran in between (a request opens a window, see WHEN IT READS). Under an hour the age
// is whole minutes ("27m ago"), from an hour on it is hours to one decimal, rounded down so a window never reads "5.0h
// ago" before it has reset. A window past its reset says neither, on the line or in the tooltip.
//
// THE LINE'S COLOUR (Level, task a80cf9fd, option A of its mockup). Only the five-hour figure ("5h 72%") is coloured,
// and bold: true yellow from 70%, red from 85%, the faint ink below. Petre: "yellow at 70 and red at 85", "yellow and
// red bold". The levels go by the PERCENT SHOWN, not the raw fraction, so 69.6% (shown as 70%) is yellow and the colour
// never disagrees with the number beside it. A refused window reads 100% and is red. A window past its reset shows 0%
// and is calm.
//
// THE WEEK'S COLOUR (task dc8d5422, Petre: "monitor and color weekly limits as we do with 5hour limits"). The week figure
// ("week 72%") follows the same rule on its own: bold yellow from 70%, bold red from 85%, by the percent shown, red while
// the week refuses, calm once past its reset (WeekLevel). Until then the week was never coloured, on the reasoning that
// the five-hour window is what stops a session within the hour; but the week is what stops the whole account for days,
// and the pace's week reserve (UsagePace, 10% by default) holds Deskbar's own work from 90%, so by the time the week
// bites it has been red for five points. Each figure keeps its own level, so a full week beside a quiet five-hour window
// shows a calm "5h" and a red "week".
//   Once the week figure is coloured it also says how long until the week resets (WeekRest): "week 78% · 2d4h", days and
// hours from a day out, the five-hour countdown's "6h12m" under a day, and "limit for 1d6h" while the week refuses (it
// said only "· limit" before). Below 70% the week stays the bare "week 7%": the countdown costs width on a narrow bar,
// where the five-hour words already trim first, and a week far from its limit has no use for it.
//   The reading schedule (Due) is NOT changed for the week. The five-hour tier reads every 20 seconds above 85% because
// that window climbed a point a minute; the week moves several times slower (a 25% five-hour window was 4% of the week
// on 2026-11-29), and the minute-by-minute reading while sessions run already catches it within a fraction of a point.
//
// A PURE CLASS: text, readings and "now" in, readings, reasons and words out. ClaudeSessions runs the probe and keeps
// the merged reading in state.json (AppState.Usage); RemoteControl's `usage` and the bar read it from there.

/// <summary>How loud a figure of the bar's usage line is, the five-hour one or the week's (see THE LINE'S COLOUR).</summary>
public enum UsageLevel
{
    /// <summary>Below 70%, or no such window: the faint ink, normal weight.</summary>
    Calm,
    /// <summary>70% to 84%: bold yellow.</summary>
    High,
    /// <summary>85% and up, a refused window included: bold red.</summary>
    Near,
}

/// <summary>
/// The bar's usage line. The left side is <see cref="Figure"/> ("5h 72%", coloured by <see cref="Level"/>) followed by
/// <see cref="Rest"/> (" · 4h33m"); the right side is <see cref="WeekFigure"/> ("week 78%", coloured by
/// <see cref="WeekLevel"/>) followed by <see cref="WeekRest"/> (" · 2d4h" once the week is coloured, else empty). A
/// record, so two lines with the same words and levels are equal and the App repaints only when one of them changes.
/// The week's level and rest come last with defaults, so a line built without them is a calm week with no countdown.
/// <see cref="SignIn"/>: a click on the line signs Claude Code in again, with no terminal (ClaudeLogin.ExpiredLine, Deskbar
/// task 69214298); false for every reading of the meter.
/// </summary>
public sealed record UsageLine(string Figure, string Rest, string WeekFigure, string Tip, UsageLevel Level,
    UsageLevel WeekLevel = UsageLevel.Calm, string WeekRest = "", bool SignIn = false)
{
    /// <summary>The whole left side as shown: "5h 72% · 4h33m".</summary>
    public string Left => Figure + Rest;

    /// <summary>The whole right side as shown: "week 78% · 2d4h", or "week 7%".</summary>
    public string Right => WeekFigure + WeekRest;
}

/// <summary>One window of the usage limit as a reading found it.</summary>
/// <param name="Utilization">The fraction of the window used, 0 to 1 (one percent resolution).</param>
/// <param name="ResetsAt">When the window resets.</param>
/// <param name="Status">The event's own word: "allowed", or what it says while the limit holds.</param>
/// <param name="ReadAt">When this window was read.</param>
public sealed record UsageWindow(double Utilization, DateTimeOffset ResetsAt, string Status, DateTimeOffset ReadAt)
{
    // The two below are worked out from the fields, so state.json does not carry them.

    /// <summary>The share used, in whole percent.</summary>
    [JsonIgnore] public int Percent => (int)Math.Round(Utilization * 100, MidpointRounding.AwayFromZero);

    /// <summary>Whether the window still allows requests ("allowed" or "allowed_warning").</summary>
    [JsonIgnore] public bool Allows => Status.StartsWith("allowed", StringComparison.Ordinal);

    /// <summary>Whether the window has reset since it was read, so what it said no longer holds.</summary>
    public bool ResetBy(DateTimeOffset now) => now >= ResetsAt;
}

/// <summary>The latest reading of both windows (either may be missing), as kept in state.json.</summary>
public sealed record UsageReading(UsageWindow? FiveHour, UsageWindow? SevenDay)
{
    /// <summary>When the latest of the two windows was read.</summary>
    [JsonIgnore] public DateTimeOffset ReadAt => new[] { FiveHour?.ReadAt, SevenDay?.ReadAt }.Max() ?? DateTimeOffset.MinValue;
}

/// <summary>What the reading schedule (UsageMeter.Due) is told about this moment.</summary>
/// <param name="LastAttempt">When the probe was last sent since Deskbar started; none before the first.</param>
/// <param name="Last">The reading kept so far, from this run or an earlier one.</param>
/// <param name="Runs">Any Claude session's turn is in flight, the manager's included.</param>
/// <param name="Waits">Work waits for a slot: a queued start or resume.</param>
/// <param name="LimitWait">A session stopped on the usage limit waits for a proof that it lifted.</param>
public sealed record UsageSchedule(DateTimeOffset Now, Maybe<DateTimeOffset> LastAttempt, UsageReading? Last, bool Runs, bool Waits, bool LimitWait);

public static class UsageMeter
{
    /// <summary>How often the meter reads while work waits for a slot.</summary>
    public static readonly TimeSpan WhileWaiting = TimeSpan.FromMinutes(3);

    /// <summary>How often the meter reads while a session runs (see the header for why it is a minute, not 10).</summary>
    public static readonly TimeSpan WhileRunning = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How often the meter reads while the five-hour window is above each share, highest share first: the first tier
    /// the window is above sets the pace (see the header).
    /// </summary>
    public static readonly IReadOnlyList<(double Above, TimeSpan Every)> HighTiers =
    [
        (0.85, TimeSpan.FromSeconds(20)),
    ];

    /// <summary>How long after a window's reset time the meter reads, so the server has rolled the window over.</summary>
    public static readonly TimeSpan AfterReset = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Why the meter should read now, or none when it should not (see the header for the list). The first reason that
    /// applies is the one given.
    /// </summary>
    public static Maybe<string> Due(UsageSchedule schedule)
    {
        if (schedule.LastAttempt.HasNoValue) return "Deskbar started";
        var since = schedule.Now - schedule.LastAttempt.Value;
        if (schedule.LimitWait && since >= UsageLimitProbe.ProbeEvery) return "a session waits for the usage limit to lift";
        if (!schedule.Runs && !schedule.Waits) return Maybe<string>.None;
        if (ResetPassed(schedule.Last?.FiveHour, schedule) || ResetPassed(schedule.Last?.SevenDay, schedule)) return "a window reset";
        if (schedule.Waits && since >= WhileWaiting) return "work waits for a slot";
        // The fastest tier the five-hour window is above, if any. A window past its reset says nothing any more, and a
        // refused one is not "near" the limit but on it: Parse records a refused window as 1.0 used with its reset still
        // ahead, so without the Allows check the 85% tier would read every 30 seconds for the whole hold. During a hold
        // the limit-wait probe (UsageLimitProbe.ProbeEvery) and the reset rule set the pace instead.
        var tier = schedule.Last?.FiveHour is { } fiveHour && fiveHour.Allows && !fiveHour.ResetBy(schedule.Now)
            ? HighTiers.TryFirst(t => fiveHour.Utilization > t.Above)
            : Maybe<(double Above, TimeSpan Every)>.None;
        if (tier.HasValue && since >= tier.Value.Every)
            return $"the five-hour window is above {tier.Value.Above * 100:0}%";
        if (schedule.Runs && since >= WhileRunning) return "sessions run";
        return Maybe<string>.None;
    }

    // A window's reset time (plus AfterReset) has passed and nothing was sent since it did.
    static bool ResetPassed(UsageWindow? window, UsageSchedule schedule) =>
        window is not null
        && schedule.Now >= window.ResetsAt + AfterReset
        && schedule.LastAttempt.Map(at => at < window.ResetsAt + AfterReset).GetValueOrDefault(true);

    /// <summary>
    /// The reading in the probe's output, or none when it has no rate_limit_event that names a window. The output may be
    /// the success's stdout or a failure's text (which carries stdout after its own words), so every line is read from
    /// its first brace, and anything that is not JSON is passed over. The last event wins.
    /// </summary>
    public static Maybe<UsageReading> Parse(string output, DateTimeOffset readAt) =>
        Event(output).Bind(info => WindowsOf(info, readAt));

    /// <summary>The probe's rate_limit_event line as printed, for the trace; none when it printed none.</summary>
    public static Maybe<string> EventLine(string output) =>
        JsonLines(output).Where(line => TypeOf(line.Json) == "rate_limit_event").Select(line => line.Text).TryLast();

    /// <summary>The session id the probe's output names (every stream-json line carries it), or none.</summary>
    public static Maybe<string> SessionId(string output) =>
        JsonLines(output).Select(line => Text(line.Json, "session_id")).Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).TryFirst();

    /// <summary>
    /// The reading to keep: the new one's windows, and the last one's for any window the new one did not name (a refused
    /// event may name only the window that refused).
    /// </summary>
    public static UsageReading Merge(UsageReading? last, UsageReading next) =>
        new(next.FiveHour ?? last?.FiveHour, next.SevenDay ?? last?.SevenDay);

    /// <summary>A figure, five-hour or week, is bold yellow from this share shown (see THE LINE'S COLOUR).</summary>
    public const int HighFrom = 70;

    /// <summary>A figure, five-hour or week, is bold red from this share shown.</summary>
    public const int NearFrom = 85;

    /// <summary>
    /// The bar's usage line: the five-hour window on the left ("5h 44%" and " · 4h33m"), the week on the right
    /// ("week 7%", or "week 78%" and " · 2d4h" once it is coloured), the tooltip that says both in full, and how loud
    /// each figure is. None while nothing was ever read.
    /// </summary>
    public static Maybe<UsageLine> Line(UsageReading? reading, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (reading is null || (reading.FiveHour is null && reading.SevenDay is null)) return Maybe<UsageLine>.None;
        // A window past its reset shows 0%, so it counts as nothing used for the colour as well.
        var shown = reading.FiveHour is { } five && !five.ResetBy(now) ? Maybe<UsageWindow>.From(five) : Maybe<UsageWindow>.None;
        var figure = reading.FiveHour is null ? "" : $"5h {shown.Map(w => w.Percent).GetValueOrDefault(0)}%";
        // " · 4h33m": the time left until the NEXT reset, and nothing else (TIME TO THE RESET). The clock times
        // of the reset and of the window's start are in the tooltip.
        var rest = shown.Map(w => $" · {(w.Allows ? "" : "limit for ")}{Left(w.ResetsAt - now)}").GetValueOrDefault("");
        // The week by the same rule (THE WEEK'S COLOUR): past its reset it shows 0% and is calm, like the five hours.
        var week = reading.SevenDay is { } seven && !seven.ResetBy(now) ? Maybe<UsageWindow>.From(seven) : Maybe<UsageWindow>.None;
        var weekFigure = reading.SevenDay is null ? "" : $"week {week.Map(w => w.Percent).GetValueOrDefault(0)}%";
        var weekLevel = LevelOf(week);
        // " · 2d4h" only once the week is coloured. A refused week is red whatever share it reports (LevelOf), so it
        // always says how long the limit holds, the way it said "· limit" before.
        var weekRest = week.Where(_ => weekLevel != UsageLevel.Calm)
            .Map(w => $" · {(w.Allows ? "" : "limit for ")}{LeftOfWeek(w.ResetsAt - now)}")
            .GetValueOrDefault("");
        var tip = $"Claude usage on this account, read at {Clock(reading.ReadAt, zone)}. It counts every use of the account, "
            + $"claude.ai and other computers included.\nFive-hour window: {Describe(reading.FiveHour, now, zone)}"
            + shown.Map(w => $" It began at {Clock(StartOf(w), zone)}, {Since(now - StartOf(w))} ago.").GetValueOrDefault("")
            + $"\nWeek: {Describe(reading.SevenDay, now, zone)}";
        return new UsageLine(figure, rest, weekFigure, tip, LevelOf(shown), weekLevel, weekRest);
    }

    // The level of a window still in force (none: past its reset or never read, so calm). A refused window is red
    // whatever share it reports: the refused shape is not measured yet (see the header), and a refusal carrying a
    // utilization below 70% must not read as calm. Otherwise the level goes by the percent shown.
    static UsageLevel LevelOf(Maybe<UsageWindow> window) =>
        window.Map(w => w.Allows ? LevelOf(w.Percent) : UsageLevel.Near).GetValueOrDefault(UsageLevel.Calm);

    /// <summary>The level for a share shown in whole percent, five-hour or week (see THE LINE'S COLOUR).</summary>
    public static UsageLevel LevelOf(int percent) =>
        percent >= NearFrom ? UsageLevel.Near
        : percent >= HighFrom ? UsageLevel.High
        : UsageLevel.Calm;

    /// <summary>`deskbar.cmd usage`'s one-line summary of the reading, the same words as the bar's line.</summary>
    public static string Summary(UsageReading? reading, DateTimeOffset now, TimeZoneInfo zone) =>
        Line(reading, now, zone).Match(
            line => $"{string.Join(" · ", new[] { line.Left, line.Right }.Where(part => part.Length > 0))} (read {Ago(now - reading!.ReadAt)})",
            () => "No usage reading yet: Deskbar reads it when it starts and while Claude sessions run or wait");

    /// <summary>The trace's words for one reading: each window's share, reset and status.</summary>
    public static string TraceText(UsageReading reading, DateTimeOffset now, TimeZoneInfo zone) =>
        $"five-hour {Describe(reading.FiveHour, now, zone)}; week {Describe(reading.SevenDay, now, zone)}";

    // One window in words for the tooltip, the trace and `usage`.
    static string Describe(UsageWindow? window, DateTimeOffset now, TimeZoneInfo zone) =>
        window is null ? "not read."
        : window.ResetBy(now) ? $"reset at {When(window.ResetsAt, now, zone)}; nothing read since."
        : $"{window.Percent}% used, {(window.Allows ? "resets" : "the limit holds until")} {When(window.ResetsAt, now, zone)}"
          + (window.Allows && window.Status != "allowed" ? $" ({window.Status})." : ".");

    // "16:10" today, "Sat 5 Dec 03:00" on another day.
    static string When(DateTimeOffset at, DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        return local.Date == TimeZoneInfo.ConvertTime(now, zone).Date
            ? Clock(at, zone)
            : local.ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture);
    }

    static string Clock(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// When a five-hour window began: its reset time less <see cref="UsageReckoning.Window"/>, the one place the five
    /// hours are written down (see WHEN THE WINDOW BEGAN).
    /// </summary>
    public static DateTimeOffset StartOf(UsageWindow fiveHour) => fiveHour.ResetsAt - UsageReckoning.Window;

    // How long since the window began, short: "27m" under an hour, "2.3h" from an hour on, rounded down (so never "5.0h"
    // while the window is still open). A clock a little behind the server's could make it negative; that reads "0m".
    static string Since(TimeSpan age) =>
        age < TimeSpan.FromHours(1)
            ? $"{(int)Math.Max(0, age.TotalMinutes)}m"
            : (Math.Floor(age.TotalHours * 10) / 10).ToString("0.0", CultureInfo.InvariantCulture) + "h";

    // The time left until a reset, hours and minutes with no space (TIME TO THE RESET): "4h33m", "2h0m", "33m" under an
    // hour. Minutes round UP, so a window with seconds left reads "1m", never "0m"; a reset already passed reads "0m"
    // (the line does not show one, since a window past its reset has no rest).
    static string Left(TimeSpan left)
    {
        var minutes = (int)Math.Ceiling(Math.Max(0, left.TotalMinutes));
        return minutes < 60 ? $"{minutes}m" : $"{minutes / 60}h{minutes % 60}m";
    }

    // The time left until the week resets (THE WEEK'S COLOUR): "2d4h" from a day out, days and whole hours with the hours
    // rounded UP the way Left rounds its minutes (so 1d0h10m reads "1d1h"), and Left's "6h12m" or "33m" under a day.
    // "Under a day" is judged on the minutes Left would show, so the last seconds before a day out read "1d0h", never
    // Left's "24h0m".
    static string LeftOfWeek(TimeSpan left)
    {
        if (Math.Ceiling(Math.Max(0, left.TotalMinutes)) < 24 * 60) return Left(left);
        var hours = (int)Math.Ceiling(left.TotalHours);
        return $"{hours / 24}d{hours % 24}h";
    }

    static string Ago(TimeSpan age) =>
        age < TimeSpan.FromMinutes(1) ? "just now"
        : age < TimeSpan.FromHours(1) ? $"{(int)age.TotalMinutes} min ago"
        : age < TimeSpan.FromDays(1) ? $"{(int)age.TotalHours} h ago"
        : $"{(int)age.TotalDays} days ago";

    // --- parsing ------------------------------------------------------------------------------------------------------

    // The rate_limit_info of the last rate_limit_event in the output.
    static Maybe<JsonElement> Event(string output) =>
        JsonLines(output)
            .Where(line => TypeOf(line.Json) == "rate_limit_event"
                && line.Json.TryGetProperty("rate_limit_info", out var info) && info.ValueKind == JsonValueKind.Object)
            .Select(line => line.Json.GetProperty("rate_limit_info"))
            .TryLast();

    static Maybe<UsageReading> WindowsOf(JsonElement info, DateTimeOffset readAt)
    {
        var unified = info.TryGetProperty("unifiedWindows", out var windows) && windows.ValueKind == JsonValueKind.Object
            ? Maybe.From(windows)
            : Maybe<JsonElement>.None;
        UsageWindow? Named(string name) =>
            unified.Bind(all => all.TryGetProperty(name, out var window) && window.ValueKind == JsonValueKind.Object ? Window(window, readAt) : Maybe<UsageWindow>.None)
                .Or(() => unified.HasNoValue && Text(info, "rateLimitType") == name ? TopLevel(info, readAt) : Maybe<UsageWindow>.None)
                .GetValueOrDefault();
        var reading = new UsageReading(Named("five_hour"), Named("seven_day"));
        return reading.FiveHour is null && reading.SevenDay is null ? Maybe<UsageReading>.None : reading;
    }

    // One window of unifiedWindows: all three fields, or none.
    static Maybe<UsageWindow> Window(JsonElement window, DateTimeOffset readAt) =>
        Number(window, "utilization").HasValue && ResetOf(window).HasValue
            ? new UsageWindow(Math.Clamp(Number(window, "utilization").Value, 0, 1), ResetOf(window).Value,
                Text(window, "status") ?? "allowed", readAt)
            : Maybe<UsageWindow>.None;

    // A resetsAt in unix seconds, or none for anything else (milliseconds, a negative, a number out of range), so an
    // unmeasured shape gives no reading rather than an exception or a reset centuries away.
    static Maybe<DateTimeOffset> ResetOf(JsonElement json) =>
        Number(json, "resetsAt").Where(seconds => seconds is >= 1e9 and < 1e11).Map(seconds => DateTimeOffset.FromUnixTimeSeconds((long)seconds));

    // The event's top-level window, used only when it has no unifiedWindows: its own utilization if it carries one, a
    // refusal as 100%, and nothing from an "allowed" with no number (which says nothing about how much is used).
    static Maybe<UsageWindow> TopLevel(JsonElement info, DateTimeOffset readAt)
    {
        var status = Text(info, "status") ?? "";
        var used = Number(info, "utilization").Or(() => status.StartsWith("allowed", StringComparison.Ordinal) ? Maybe<double>.None : 1.0);
        return ResetOf(info).HasValue && used.HasValue
            ? new UsageWindow(Math.Clamp(used.Value, 0, 1), ResetOf(info).Value, status, readAt)
            : Maybe<UsageWindow>.None;
    }

    // Every line of the output that holds a JSON object from its first brace on, parsed. The documents are cloned out
    // so nothing has to be disposed by the caller.
    internal static IEnumerable<(string Text, JsonElement Json)> JsonLines(string output) =>
        output.Split('\n')
            .Select(line => line.Trim())
            .Select(line => line.IndexOf('{') >= 0 ? line[line.IndexOf('{')..] : "")
            .Where(line => line.Length > 0)
            .Select(line => (Text: line, Json: TryParse(line)))
            .Where(line => line.Json.HasValue)
            .Select(line => (line.Text, line.Json.Value));

    static Maybe<JsonElement> TryParse(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : Maybe<JsonElement>.None;
        }
        catch (JsonException)
        {
            return Maybe<JsonElement>.None;
        }
    }

    static string? TypeOf(JsonElement json) => Text(json, "type");

    internal static string? Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static Maybe<double> Number(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : Maybe<double>.None;
}
