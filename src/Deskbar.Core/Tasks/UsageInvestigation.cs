using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE USAGE INVESTIGATOR (sections 4 to 6 of docs/superpowers/specs/2026-11-29-usage-watch-design.md, Deskbar task 5037cb22,
// step 2 of the usage watch). Petre, on 2026-11-29: "if abnormality is found by the investigator, it should tell the
// manager to alert me".
//
// When a burst trips (the alarm of the design's section 2, a later step; until then `usage investigate` by hand), Deskbar
// adds a task in the Deskbar workspace, writes the digest on it (UsageDigest) and starts ONE session on it: this file
// holds the pure half of that. The record kept for each investigation, the cooldown that decides whether a trip starts
// one, adds a line to the open one, or waits, and the session's start arguments and brief. The App does the rest
// (UsageInvestigations in Deskbar.App).
//
// WHY A SESSION AT ALL, when the digest is code: the morning's real finding (the stall nudge counted limit time as stall
// time) was a bug read off timestamps, not a sum. So the session runs on Sonnet (`usage-investigator-model`, Haiku
// possible), in a folder of its own under the state folder like the manager (no repository's CLAUDE.md, MCP servers or
// skills: a lean start), uncapped and with a narrow tool list so its cost stays bounded (StartArguments below).

/// <summary>
/// One investigation, as Deskbar keeps it in state.json (AppState.UsageInvestigations): its task, the signal that started
/// it and when, the investigator session once it is known (none when the day's cap left it a digest only), and whether
/// that session already sent its `usage alert` (one per investigation).
/// </summary>
public sealed record UsageInvestigation(Guid TaskId, string Signal, DateTimeOffset At)
{
    /// <summary>The investigator's session id, once the start found it; null for a digest without a session.</summary>
    public string? SessionId { get; init; }

    /// <summary>A session was started for it (false: the day's cap was reached, so the task holds the digest only).</summary>
    public bool Started { get; init; }

    /// <summary>The session sent its `usage alert`; a second is refused.</summary>
    public bool Alerted { get; init; }

    /// <summary>The session was stopped once its question was up (UsageInvestigations' tick), so it is not stopped twice.</summary>
    public bool Stopped { get; init; }
}

/// <summary>What a trip does, by the cooldown (<see cref="UsageInvestigations.Decide"/>).</summary>
public abstract record InvestigationStep
{
    /// <summary>Add a task with the digest and start a session on it.</summary>
    public sealed record Start : InvestigationStep;

    /// <summary>The day's cap is reached: add the task with the digest, start no session.</summary>
    public sealed record DigestOnly : InvestigationStep;

    /// <summary>An investigation is open: add a Deskbar line with the new numbers to its task, start nothing.</summary>
    public sealed record AddLine(Guid TaskId) : InvestigationStep;

    /// <summary>Too soon after the last one closed: nothing, <paramref name="Why"/> goes to the trace.</summary>
    public sealed record Wait(string Why) : InvestigationStep;
}

public static class UsageInvestigations
{
    /// <summary>After an investigation closes, the same signal starts no new one for this long.</summary>
    public static readonly TimeSpan SameSignalGap = TimeSpan.FromMinutes(60);

    /// <summary>After an investigation closes, a different signal starts no new one for this long.</summary>
    public static readonly TimeSpan AnyGap = TimeSpan.FromMinutes(15);

    /// <summary>The investigations a day may start sessions for, by default (the setting `usage-investigations-per-day`).</summary>
    public const int PerDay = 4;

    /// <summary>The records kept in state.json: two days is enough for the day's cap and the cooldown.</summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(2);

    /// <summary>The model by default (the setting `usage-investigator-model`).</summary>
    public const string DefaultModel = "sonnet";

    /// <summary>
    /// The cooldown (section 5). One investigation at a time: while one's task is open (not done, not closed, not gone), a
    /// trip of any signal adds a line to it. After it closes, the same signal waits <see cref="SameSignalGap"/> and any
    /// other <see cref="AnyGap"/>. At most <paramref name="perDay"/> sessions a local day; a trip past that gets the digest
    /// alone. A trip made by hand (<see cref="UsageTrip.Manual"/>) is Petre's own ask: it skips the gaps and the cap, never
    /// the one-at-a-time rule.
    /// </summary>
    public static InvestigationStep Decide(IReadOnlyList<UsageInvestigation> past, TaskBoard board, UsageTrip trip, int perDay,
        TimeZoneInfo zone)
    {
        var tasks = past.Select(p => (Record: p, Task: board.Tasks.TryFirst(t => t.Id == p.TaskId))).ToList();
        var open = tasks.Where(p => p.Task.Map(IsOpen).GetValueOrDefault(false)).OrderByDescending(p => p.Record.At).ToList();
        if (open.Count > 0) return new InvestigationStep.AddLine(open[0].Record.TaskId);
        if (trip.Signal == UsageTrip.Manual) return new InvestigationStep.Start();

        var recent = tasks.Select(p => (p.Record, Closed: ClosedAt(p.Record, p.Task)))
            .Where(p => trip.At - p.Closed < (p.Record.Signal == trip.Signal ? SameSignalGap : AnyGap))
            .ToList();
        if (recent.Count > 0)
            return new InvestigationStep.Wait(
                $"the investigation of {recent[0].Record.Signal} closed at {recent[0].Closed.ToString("HH:mm", CultureInfo.InvariantCulture)} UTC, too recently");

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(trip.At, zone).DateTime);
        var startedToday = past.Count(p => p.Started && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(p.At, zone).DateTime) == today);
        return startedToday >= perDay ? new InvestigationStep.DigestOnly() : new InvestigationStep.Start();
    }

    /// <summary>An investigation's task is open while it is neither done nor closed: asked, working, or not yet begun.</summary>
    public static bool IsOpen(TaskItem task) => task.Status is not (TaskStatus.Done or TaskStatus.Closed);

    // When an investigation ended: its task's last move to Done or Closed, else (a task finished before the status log
    // existed, or deleted) the task's last change, else the investigation's own start.
    static DateTimeOffset ClosedAt(UsageInvestigation record, Maybe<TaskItem> task) =>
        task.Match(
            t => t.StatusLog.Where(c => c.To is TaskStatus.Done or TaskStatus.Closed).Select(c => c.At).DefaultIfEmpty(t.UpdatedAt).Max(),
            () => record.At);

    /// <summary>The records still worth keeping at <paramref name="now"/> (<see cref="KeptFor"/>).</summary>
    public static IReadOnlyList<UsageInvestigation> Kept(IReadOnlyList<UsageInvestigation> past, DateTimeOffset now) =>
        past.Where(p => now - p.At < KeptFor).ToList();

    /// <summary>The investigation task's title: "Usage alarm 10:04: 18 points in 15 minutes" (local time).</summary>
    public static string Title(UsageTrip trip, TimeZoneInfo zone) =>
        $"Usage alarm {TimeZoneInfo.ConvertTime(trip.At, zone).ToString("HH:mm", CultureInfo.InvariantCulture)}: {trip.Summary}";

    /// <summary>
    /// The Deskbar line a further trip adds to an open investigation (section 5): the new signal and its numbers, so the
    /// session and Petre see the burst went on.
    /// </summary>
    public static string FurtherTrip(UsageTrip trip, TimeZoneInfo zone) =>
        $"Tripped again at {TimeZoneInfo.ConvertTime(trip.At, zone).ToString("HH:mm", CultureInfo.InvariantCulture)}: {trip.Signal}, {trip.Summary}.";

    /// <summary>
    /// The investigation that may send `usage alert` from <paramref name="sessionId"/>: an open one whose session it is and
    /// that has not alerted yet. The refusal says which of those failed, for the session to read.
    /// </summary>
    public static Result<UsageInvestigation> AlertFrom(IReadOnlyList<UsageInvestigation> past, TaskBoard board, string sessionId) =>
        past.Where(p => p.SessionId is { } own && string.Equals(own, sessionId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.At).TryFirst()
            .ToResult("usage alert is only for Deskbar's usage investigator session, and this session is not one")
            .Ensure(p => !p.Alerted, "this investigation already sent its usage alert; one is all it gets")
            .Ensure(p => board.Tasks.TryFirst(t => t.Id == p.TaskId).Map(IsOpen).GetValueOrDefault(false),
                "this investigation's task is done or closed, so there is nothing to alert about");
}

/// <summary>The investigator session's folder, start arguments and brief (section 4).</summary>
public static class UsageInvestigator
{
    /// <summary>The folder's name under the state folder: the session's own, with nothing in it.</summary>
    public const string FolderName = "usage-investigator";

    /// <summary>The name Claude Code shows for the session.</summary>
    public const string Name = "Deskbar usage investigator";

    public static string FolderIn(string stateDir) => Path.Combine(stateDir, FolderName);

    /// <summary>
    /// Whether <paramref name="folder"/> (a caller's --from, a hook's cwd) is the investigator's folder. An empty
    /// <paramref name="investigatorFolder"/> (no investigator in this copy) matches nothing. Same rule as the manager's.
    /// </summary>
    public static bool IsInvestigator(string? folder, string investigatorFolder, Func<string, string> longPath) =>
        ManagerSession.IsManager(folder, investigatorFolder, longPath);

    /// <summary>
    /// `claude --bg` for the investigator, run in its folder (section 4). The model by the setting; Remote Control held off
    /// like a task session's (ClaudeStart.RemoteControlOff); no MCP servers (--strict-mcp-config with none given);
    /// permission mode dontAsk, so anything not on the allow list is refused rather than asked; and the allow list is the
    /// spec's: Read on the transcripts (<paramref name="projectsDir"/>, ~/.claude/projects) and on its own folder; the shim
    /// for `task show`, `task cost`, `task costs`, `task family`, `usage` and `usage alert`, and its own task's `comment`,
    /// `ask`, `status-line` and `done`; and `claude agents --json`. Two more shim verbs carry out what Petre may choose in
    /// answer: `task close` (with --stop-claude, the named session's stop) and `task add` (a backlog task with the findings);
    /// the brief limits both to his choice. Everything else is disallowed (the manager's list: the Agent tool, editing,
    /// the web, scheduling), so its cost stays bounded. A wake's resume is bare and keeps these (ManagerSession notes the
    /// measurement), so a reply on its task resumes it with the same limits.
    /// </summary>
    public static IReadOnlyList<string> StartArguments(string model, string shimPath, string projectsDir, string ownFolder,
        string firstMessage)
    {
        var shim = shimPath.Replace('\\', '/');
        return
        [
            "--bg", "--model", model, "--settings", ClaudeStart.RemoteControlOff, $"--name={Name}", "--strict-mcp-config",
            "--permission-mode", "dontAsk",
            "--allowedTools",
            ManagerSession.PicturesRule(projectsDir), ManagerSession.PicturesRule(ownFolder),
            .. new[] { "task show", "task cost", "task costs", "task family", "task comment", "task ask", "task status-line",
                "task done", "task close", "task add", "usage alert" }.Select(verb => $"Bash({shim} {verb}:*)"),
            $"Bash({shim} usage)",
            "Bash(claude agents --json)",
            "--disallowedTools", .. ManagerSession.DisallowedTools,
            "--", firstMessage,
        ];
    }

    /// <summary>
    /// The line the SessionStart hook gives the investigator in place of a task session's briefing: its session id, which
    /// every `task` and `usage alert` command it runs must carry, since it is joined to its task only once Deskbar finds it.
    /// </summary>
    public static string SessionStartLine(string sessionId) =>
        $"Deskbar: you are Deskbar's usage investigator, and this Claude Code session is {sessionId}. "
        + $"Pass --session {sessionId} to every task and usage alert command you run.";

    /// <summary>
    /// The investigator's brief, its first message (section 4): what tripped, where the digest is, what to check and how
    /// cheaply, the two endings, and what it must never do. <paramref name="shim"/> is the shim's path as the session must
    /// type it.
    /// </summary>
    public static string Brief(TaskItem task, UsageTrip trip, string shim, TimeZoneInfo zone)
    {
        var id = task.Id.ToString()[..8];
        var at = TimeZoneInfo.ConvertTime(trip.At, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
        return string.Join("\n", new[]
        {
            $"Deskbar usage investigation, task {id} \"{task.Title}\". You are Deskbar's usage investigator: a burst of token use tripped "
            + $"{trip.Signal} at {at} ({trip.Summary}), and you find out whether it was waste.",
            $"Call the Deskbar shim exactly as written here (full path, forward slashes, any quotes kept), never a variable: {shim}. Pass --session <your session id> (from the SessionStart line) to every task and usage alert command.",
            "",
            $"1. Read the digest: Deskbar's first line on your task, with `{shim} task show {id}`. It is code, not a guess: the window, "
            + "the spend by the road that woke each session, the top sessions with their transcripts, the cold reloads and the empty wakes.",
            "2. Check it against the transcripts of the top sessions. Read only their tails (Read with an offset near the end, about 200 "
            + "lines), never a whole file. For each, decide: did real work, reloaded and found nothing, looped, or was woken by a road that "
            + "should not have fired (a stall nudge to a session that was waiting on the usage limit, say). Timestamps tell more than sums.",
            $"   Also there: `{shim} usage` (the meter now), `{shim} task cost <id>`, `{shim} task costs`, `{shim} task family <id>`, "
            + "`claude agents --json` (what runs now).",
            "3. Then one of two endings:",
            $"   - Nothing abnormal (real work the user started, say): `{shim} task status-line \"<one-line finding>\" --session <id>`, "
            + $"then `{shim} task done --session <id>`. No alert.",
            $"   - Something abnormal (waste, a loop, a Deskbar road that fired when it should not, spend from elsewhere): `{shim} task ask - --session <id>` "
            + "with, on stdin, what you found in a few lines and at most three numbered options for the user, for example \"stop the session of "
            + $"task X\" or \"add a task to fix the stall nudge\". Then `{shim} usage alert - --session <id>` with one short line on stdin: what "
            + "you found and the points it spent. Deskbar wakes the manager with it so the user hears; it is accepted once.",
            "4. Then stop.",
            "",
            "Never stop, resume or message another session, change a setting, edit a file, touch git, or change any task but your own. When the "
            + $"user answers, do exactly what they chose if it is one of: stop the named session (`{shim} task close <id> --stop-claude`) or "
            + $"add a backlog task with your findings (`{shim} task add - --session <id>`, the title on stdin). Anything else, hand back to them with task ask.",
        });
    }
}
