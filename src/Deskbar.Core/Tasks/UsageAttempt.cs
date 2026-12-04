using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHY THE BAR SHOWS NO LIMITS (Deskbar-reports #31, task f1021786). A colleague asked "why don't i see my claude limits
// in the bar?": her bar showed the session stepper ("1/10") and no "5h" or "week" figure at all, and her debug dump said
// nothing about the usage meter, with tracing off. Another colleague's dump on the same release had "usage read (Deskbar
// started): five-hour 9% used", so the meter works in general; on her machine the probe ran (it always runs once when
// Deskbar starts, UsageMeter.Due) and no reading came of it. Why is exactly what nobody could tell from her report.
//
// So the meter now remembers what its LAST ATTEMPT came to, in memory (ClaudeSessions.NoteUsage), and says it in three
// places, so the next machine that shows no limits answers the question itself:
//   * the bar: with no reading kept and an attempt that failed, the usage line reads a faint "5h ?" (MissingLine), and
//     its tooltip says when Deskbar asked, what came back and that `deskbar usage` has the details. Nothing shows while
//     the first attempt is still running or was never made, so a normal start does not flash a question mark;
//   * `deskbar usage` (and so the manager, which reads it): a lastAttempt object (RemoteControl.Usage);
//   * the debug dump: a "Claude usage meter" section (Describe), so "Report a problem…" carries it with tracing off.
//
// What is kept from the probe's output, measured on Petre's machine on 2026-12-04 (Claude Code 2.1.336): the first line,
// type "system", subtype "init", carries "claude_code_version" and "apiKeySource" ("none" when Claude Code is signed in
// to a Claude account with /login). Those two are what tell one machine from another here (an old Claude Code, or one
// that runs on an API key), so they are kept by name. The init line itself is not kept: it runs to thousands of
// characters (every tool, agent and plugin) and holds the folder names of the user's setup. The rest of the output, the
// answer, the rate_limit_event or an error, is kept as its last TailLength characters: an error message, or the
// event line and the result whole (about 700 characters together on 2026-12-04).
//
// A PURE CLASS: output, outcome and times in, record and words out.

/// <summary>What one attempt to read the usage meter came to.</summary>
public enum UsageAttemptOutcome
{
    /// <summary>The probe's output had a rate_limit_event naming a window: a reading was kept.</summary>
    Read,
    /// <summary>The output had no rate_limit_event at all.</summary>
    NoEvent,
    /// <summary>The output had a rate_limit_event, but no window could be read from it.</summary>
    NoWindow,
    /// <summary>
    /// The probe did not run to an answer: ClaudeCli.Run failed (Claude Code not found, could not start, timed out, exited
    /// non-zero) with no reading in what it printed, or reading the output threw. The error is the tail.
    /// </summary>
    Failed,
}

/// <summary>
/// The last attempt to read the usage meter: when, why it was due (UsageMeter.Due's reason), what it came to, the Claude
/// Code version and API key source the probe's init line named (empty when it printed none), and the end of what it printed
/// or the error (see the header for what is kept and what is not).
/// </summary>
public sealed record UsageAttempt(DateTimeOffset At, string Reason, UsageAttemptOutcome Outcome, string Version, string KeySource, string Tail)
{
    /// <summary>How much of the probe's output (its init line left out) is kept: the end, where an error is.</summary>
    public const int TailLength = 1500;

    /// <summary>
    /// The attempt the probe's output describes. <paramref name="output"/> is what the CLI printed, or the failure's text
    /// (which carries stdout after its own words), exactly what ClaudeSessions hands UsageMeter.Parse; <paramref name="failed"/>
    /// says the CLI call failed (ClaudeCli.Run's Failure). A failure that still printed a readable event counts as a read.
    /// </summary>
    public static UsageAttempt Of(DateTimeOffset at, string reason, string output, bool read, bool failed = false)
    {
        var lines = UsageMeter.JsonLines(output).ToArray();
        var init = lines.Select(line => line.Json)
            .Where(json => UsageMeter.Text(json, "type") == "system" && UsageMeter.Text(json, "subtype") == "init")
            .TryFirst();
        var outcome = read ? UsageAttemptOutcome.Read
            : failed ? UsageAttemptOutcome.Failed
            : UsageMeter.EventLine(output).HasValue ? UsageAttemptOutcome.NoWindow
            : UsageAttemptOutcome.NoEvent;
        return new UsageAttempt(at, reason, outcome,
            init.Map(json => UsageMeter.Text(json, "claude_code_version") ?? "").GetValueOrDefault(""),
            init.Map(json => UsageMeter.Text(json, "apiKeySource") ?? "").GetValueOrDefault(""),
            TailOf(WithoutInit(output)));
    }

    /// <summary>An attempt that came to no output: the probe could not run, or reading its output threw.</summary>
    public static UsageAttempt Failure(DateTimeOffset at, string reason, string error) =>
        new(at, reason, UsageAttemptOutcome.Failed, "", "", TailOf(error));

    // The output without its init line (see the header: long, and it names the user's folders). Lines are matched by the
    // same rule UsageMeter reads them by, from the first brace.
    static string WithoutInit(string output) =>
        string.Join("\n", output.Split('\n').Where(line => !IsInit(line)));

    static bool IsInit(string line) =>
        UsageMeter.JsonLines(line).Any(json => UsageMeter.Text(json.Json, "type") == "system" && UsageMeter.Text(json.Json, "subtype") == "init");

    static string TailOf(string text)
    {
        var flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length <= TailLength ? flat : "..." + flat[^TailLength..];
    }
}

public static class UsageAttempts
{
    /// <summary>
    /// The bar's usage line while no reading is kept and the last attempt failed: a faint "5h ?" with a tooltip saying why
    /// (see the header). None while a reading exists, or no attempt was made yet, or the last one read (its reading then
    /// exists too), so the bar shows "5h ?" only when Deskbar asked and got nothing.
    /// </summary>
    public static Maybe<UsageLine> MissingLine(UsageReading? reading, UsageAttempt? attempt, TimeZoneInfo zone) =>
        HasReading(reading) || attempt is null || attempt.Outcome == UsageAttemptOutcome.Read
            ? Maybe<UsageLine>.None
            : new UsageLine("5h ?", "", "", Tip(attempt, zone), UsageLevel.Calm);

    static bool HasReading(UsageReading? reading) => reading is { FiveHour: not null } or { SevenDay: not null };

    // The tooltip: what happened, in words a user reads, and where the details are.
    static string Tip(UsageAttempt attempt, TimeZoneInfo zone) =>
        $"Claude's usage limits could not be read on this computer.\nDeskbar asked Claude Code at {Clock(attempt.At, zone)}: "
        + $"{Said(attempt.Outcome)}{VersionWords(attempt)}{ErrorWords(attempt)}\nIt asks again while Claude sessions run. "
        + "Run deskbar usage, or send a report (Report a problem…), for what Claude Code printed.";

    // A failed attempt's error, its first ErrorInTip characters, in the tooltip: the error usually leads (ClaudeCli's
    // failure text puts its own words before what was printed), and it is the likeliest answer to "why no limits".
    static string ErrorWords(UsageAttempt attempt) =>
        attempt.Outcome != UsageAttemptOutcome.Failed || attempt.Tail.Length == 0 ? ""
        : $"\n{(attempt.Tail.Length <= ErrorInTip ? attempt.Tail : attempt.Tail[..ErrorInTip] + "...")}";

    const int ErrorInTip = 200;

    /// <summary>What an outcome means, in words: the tooltip's and the dump's.</summary>
    public static string Said(UsageAttemptOutcome outcome) => outcome switch
    {
        UsageAttemptOutcome.Read => "it reported the limits.",
        UsageAttemptOutcome.NoEvent => "its answer carried no usage figures (no rate_limit_event).",
        UsageAttemptOutcome.NoWindow => "its answer had a rate_limit_event, but no window Deskbar could read.",
        _ => "the request did not complete.",
    };

    static string VersionWords(UsageAttempt attempt) =>
        attempt.Version.Length == 0 && attempt.KeySource.Length == 0 ? ""
        : $" (Claude Code {(attempt.Version.Length == 0 ? "version unknown" : attempt.Version)}"
          + $"{(attempt.KeySource.Length == 0 ? "" : $", API key source {attempt.KeySource}")})";

    /// <summary>
    /// The debug dump's section: the reading kept and the last attempt, one fact a line, in the dump's two-column layout.
    /// </summary>
    public static string Describe(UsageReading? reading, UsageAttempt? attempt, DateTimeOffset now, TimeZoneInfo zone)
    {
        static string Line(string name, string value) => $"  {name,-26} {value}\n";
        return Line("reading kept", HasReading(reading) ? UsageMeter.TraceText(reading!, now, zone) : "none")
            + (attempt is null
                ? Line("last attempt", "none since Deskbar started (it reads when it starts and while Claude sessions run or wait)")
                : Line("last attempt", $"{Clock(attempt.At, zone)} ({attempt.Reason}): {attempt.Outcome}, {Said(attempt.Outcome)}")
                  + Line("claude code version", attempt.Version.Length == 0 ? "not printed" : attempt.Version)
                  + Line("api key source", attempt.KeySource.Length == 0 ? "not printed" : attempt.KeySource)
                  + Line("what it printed (end)", attempt.Tail.Length == 0 ? "nothing" : attempt.Tail));
    }

    static string Clock(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
}
