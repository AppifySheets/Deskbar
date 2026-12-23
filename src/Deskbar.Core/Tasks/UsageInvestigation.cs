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

    /// <summary>
    /// Deskbar stopped the session while its question is up (UsageInvestigations.Ticked): it is not stopped twice, and the
    /// keeper does not resume it (UsageInvestigations.Resting). Cleared once the session works again or the task stops waiting.
    /// </summary>
    public bool Stopped { get; init; }

    /// <summary>
    /// The latest start of its session failed (an untrusted folder, a `claude --bg` that exited, no session found), so no
    /// session works on it. A start Claude Code only listed late (LateListing) is not a failure. Cleared when the session is
    /// started again (UsageInvestigations.Decide's StartAgain). Nor is a session waiting on a question at its start
    /// (WaitingAtStart): it joins the task, and the task's line says how to answer it.
    /// </summary>
    public bool StartFailed { get; init; }

    /// <summary>How often a further trip started its session again after a failed start (at most UsageInvestigations.Restarts).</summary>
    public int Restarts { get; init; }

    /// <summary>When its session was last started (the trip, or the restart); null for a digest only and for records kept
    /// before this existed, which count from <see cref="At"/>.</summary>
    public DateTimeOffset? StartedAt { get; init; }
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

    /// <summary>
    /// An investigation is open but no session ever worked on it (its start failed, or the day's cap left it a digest and
    /// the cap allows one now): add the line and start its session, on the same task.
    /// </summary>
    public sealed record StartAgain(Guid TaskId) : InvestigationStep;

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
    /// How often further trips start a failed investigation's session again (so at most three starts in all): a start that
    /// fails for a reason no retry cures, such as a folder still untrusted, must not be tried on every trip for the rest of
    /// the day.
    /// </summary>
    public const int Restarts = 2;

    /// <summary>
    /// How long a start may go without a session before a trip counts it as gone (NoSessionYet). A start waits about 30
    /// seconds for `claude --bg` and 12 for its listing, and a late-listed one joins its task within a minute or two.
    /// </summary>
    public static readonly TimeSpan StartGrace = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long an investigation whose question is up still takes further trips as lines (TakesLines). Past this the burst
    /// it asked about is over, and a trip is a new burst with an investigation of its own (Deskbar task e8bdad42). It is
    /// at least as long as every gap of the cooldown, the usage one's and the memory one's, so a trip past it has always
    /// waited out the gap the waiting investigation would have imposed had it closed when it asked.
    /// </summary>
    public static readonly TimeSpan WaitingTakesLines = TimeSpan.FromMinutes(60);

    /// <summary>
    /// The cooldown (section 5). One investigation at a time: while one's task is open (not done, not closed, not gone) and
    /// still on its burst (<see cref="TakesLines"/>), a trip of any signal adds a line to it. After it closes, the same
    /// signal waits <see cref="SameSignalGap"/> and any other <see cref="AnyGap"/>. One whose question has waited longer
    /// than <see cref="WaitingTakesLines"/> no longer counts: its question stays up for Petre, and a trip starts a new
    /// investigation as if it had closed (for a memory alarm the new one then closes it: MemoryInvestigations.Replaced). At most <paramref name="perDay"/> sessions a local day; a trip past that gets the
    /// digest alone. A trip made by hand (<see cref="UsageTrip.Manual"/>) is Petre's own ask: it skips the gaps and the cap,
    /// never the one-at-a-time rule.
    /// </summary>
    public static InvestigationStep Decide(IReadOnlyList<UsageInvestigation> past, TaskBoard board, UsageTrip trip, int perDay,
        TimeZoneInfo zone) =>
        Decide(past, board, trip, perDay, zone, SameSignalGap, AnyGap);

    /// <summary>
    /// The same cooldown with the two gaps given, so the memory investigator (MemoryInvestigations, spec section 5) shares
    /// the rule with its own 30 minutes for both: it has two signals of a different kind and one gap is enough.
    /// </summary>
    public static InvestigationStep Decide(IReadOnlyList<UsageInvestigation> past, TaskBoard board, UsageTrip trip, int perDay,
        TimeZoneInfo zone, TimeSpan sameSignalGap, TimeSpan anyGap)
    {
        var tasks = past.Select(p => (Record: p, Task: board.Tasks.TryFirst(t => t.Id == p.TaskId))).ToList();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(trip.At, zone).DateTime);
        // Counted on the day the session was started, so a digest only started on a later day counts on that day.
        var startedToday = past.Count(p => p.Started && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(p.StartedAt ?? p.At, zone).DateTime) == today);
        // THE OPEN ONE is an investigation still on its burst. One whose question has been up past WaitingTakesLines is left
        // out: on 2026-12-08 the 17:52 alarm asked a question that stayed unanswered for four days, and twenty trips of every
        // signal on 9 and 10 December became "Tripped again" lines on its task. None of them had to do with its burst, and
        // none was looked at (Deskbar task e8bdad42, Petre's pick A).
        var open = tasks.Where(p => p.Task.Map(t => TakesLines(t, trip.At)).GetValueOrDefault(false)).OrderByDescending(p => p.Record.At).ToList();
        // An open investigation no session ever worked on would otherwise swallow every later trip as a line on a task
        // nobody reads (2026-11-29: the 15:41 start failed on an untrusted folder, and the 16:25 trips became lines only,
        // Deskbar task e69d3fcc). So such a trip starts the session again, still on the one open task: one whose start
        // failed, up to Restarts times, and one the day's cap left a digest once the cap allows a session again.
        if (open.Count > 0)
            return open[0] is var (record, task) && NoSessionYet(record, task.Value, trip.At)
                && (record.Started ? record.Restarts < Restarts : trip.Signal == UsageTrip.Manual || startedToday < perDay)
                ? new InvestigationStep.StartAgain(record.TaskId)
                : new InvestigationStep.AddLine(open[0].Record.TaskId);
        if (trip.Signal == UsageTrip.Manual) return new InvestigationStep.Start();

        // Only investigations that ended count for the gaps. One still waiting on its question past WaitingTakesLines has no
        // end yet, and its task's last change (ClosedAt's fallback) is whatever touched it last, a Deskbar line or a
        // keep-warm turn, which would hold every trip back. WaitingTakesLines covers the gaps it would have imposed.
        var recent = tasks.Where(p => !p.Task.Map(IsOpen).GetValueOrDefault(false))
            .Select(p => (p.Record, Closed: ClosedAt(p.Record, p.Task)))
            .Where(p => trip.At - p.Closed < (p.Record.Signal == trip.Signal ? sameSignalGap : anyGap))
            .ToList();
        if (recent.Count > 0)
            return new InvestigationStep.Wait(
                $"the investigation of {recent[0].Record.Signal} closed at {recent[0].Closed.ToString("HH:mm", CultureInfo.InvariantCulture)} UTC, too recently");

        return startedToday >= perDay ? new InvestigationStep.DigestOnly() : new InvestigationStep.Start();
    }

    // No session has worked on the investigation and none is on its way: the start failed (a start still in flight, or one
    // Claude Code listed late, is neither failed nor without its Started), or none was started (a digest only), and the task
    // holds no session and the record names none.
    //
    // A start that never reported back counts as gone after StartGrace: the app closed (an update, a crash) before its
    // session was found, so Failed never ran, or a start listed late died before Claude Code listed it. Without the grace
    // such a record would read "in flight" for its two days in state.json and swallow every trip again (review of the
    // branch, finding 1). A record kept before StartedAt existed counts from its trip.
    static bool NoSessionYet(UsageInvestigation record, TaskItem task, DateTimeOffset now) =>
        record.SessionId is null && task.Sessions.Count == 0
        && (!record.Started || record.StartFailed || now - (record.StartedAt ?? record.At) >= StartGrace);

    /// <summary>An investigation's task is open while it is neither done nor closed: asked, working, or not yet begun.</summary>
    public static bool IsOpen(TaskItem task) => task.Status is not (TaskStatus.Done or TaskStatus.Closed);

    /// <summary>
    /// Whether an investigation's task takes a trip at <paramref name="at"/> as a line: it is open, and either not waiting on
    /// the user (at work, or not yet begun) or its question has been up for less than <see cref="WaitingTakesLines"/>
    /// (RepliedTasks.AskedAt: the ask, or a later restore of a set-aside question). A question asked within the hour is
    /// about the burst still going on, so the trip belongs with it; an older one is Petre's to answer and the trip is news.
    /// </summary>
    public static bool TakesLines(TaskItem task, DateTimeOffset at) =>
        IsOpen(task) && (task.Status != TaskStatus.WaitingOnYou || at - RepliedTasks.AskedAt(task) < WaitingTakesLines);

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
    /// session and Petre see the burst went on. A trip that carries its spend says how its points were counted: the digest
    /// above it counts another way, and only the trip that opened the investigation is priced again there (report #188).
    /// </summary>
    public static string FurtherTrip(UsageTrip trip, TimeZoneInfo zone) =>
        $"Tripped again at {TimeZoneInfo.ConvertTime(trip.At, zone).ToString("HH:mm", CultureInfo.InvariantCulture)}: {trip.Signal}, {trip.Summary}."
        + (trip.Spent is { } spent
            ? $" The alarm counts dollars without cache reads, at ${spent.Rate.DollarsPerPoint.ToString("0.00", CultureInfo.InvariantCulture)} a point ({spent.Rate.Source}), so the digest's points for the same calls can differ."
            : "");

    /// <summary>
    /// The open investigation whose session is <paramref name="sessionId"/>, alerted or not: what `memory stop` needs, since
    /// the investigator is resumed to carry out the user's answer after it has sent its one alert. The refusal says which
    /// of the two failed, for the session to read; <paramref name="verb"/> is the pipe form named in it ("usage alert",
    /// "memory stop"), and its first word says which investigator the forms are for.
    /// </summary>
    public static Result<UsageInvestigation> OpenFrom(IReadOnlyList<UsageInvestigation> past, TaskBoard board, string sessionId,
        string verb = "usage alert") =>
        past.Where(p => p.SessionId is { } own && string.Equals(own, sessionId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.At).TryFirst()
            .ToResult($"{verb} is only for Deskbar's {verb.Split(' ')[0]} investigator session, and this session is not one")
            .Ensure(p => board.Tasks.TryFirst(t => t.Id == p.TaskId).Map(IsOpen).GetValueOrDefault(false),
                $"this investigation's task is done or closed, so {verb} has nothing to act on");

    /// <summary>
    /// The investigation that may send `usage alert` (or, with <paramref name="verb"/>, `memory alert`) from
    /// <paramref name="sessionId"/>: an open one whose session it is and that has not alerted yet. The refusal says which of
    /// those failed, for the session to read. The usage words are unchanged: the default verb is "usage alert".
    /// </summary>
    public static Result<UsageInvestigation> AlertFrom(IReadOnlyList<UsageInvestigation> past, TaskBoard board, string sessionId,
        string verb = "usage alert") =>
        past.Where(p => p.SessionId is { } own && string.Equals(own, sessionId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.At).TryFirst()
            .ToResult($"{verb} is only for Deskbar's {verb.Split(' ')[0]} investigator session, and this session is not one")
            .Ensure(p => !p.Alerted, $"this investigation already sent its {verb}; one is all it gets")
            .Ensure(p => board.Tasks.TryFirst(t => t.Id == p.TaskId).Map(IsOpen).GetValueOrDefault(false),
                "this investigation's task is done or closed, so there is nothing to alert about");

    /// <summary>
    /// Whether the keeper must leave <paramref name="taskId"/> alone: its investigator was stopped by Deskbar while its
    /// question is up (<see cref="Ticked"/>). The keeper resumes the missing session of any task waiting on the user
    /// after two minutes (SessionKeeper.Plan); for an investigator that undid the stop, the tick stopped it again, and
    /// after three rounds the loop guard gave up and set the question aside (review of the branch, bug 1). Petre's answer
    /// still resumes it, by the comment roads, which the keeper does not decide.
    /// </summary>
    public static bool Resting(IReadOnlyList<UsageInvestigation> past, TaskBoard board, Guid taskId) =>
        past.Any(p => p.TaskId == taskId && p.Stopped)
        && board.Tasks.Any(t => t.Id == taskId && t.Status == TaskStatus.WaitingOnYou);

    /// <summary>
    /// One sessions poll for one investigation (the App's UsageInvestigationActions.Tick carries it out): the record as it
    /// now stands, and the listed session to stop, if one is due.
    ///
    /// THE SESSION ID follows the task: the task's newest live session, else the record's own, else the task's last. A
    /// start not listed in time joins its task later through the poll, and a resume (`claude --bg --resume`) can bring
    /// the conversation up under a new id, which joins the task by its resume message; either way `usage alert` is
    /// accepted only from the id on the record, so the record must follow (review, risk 5).
    ///
    /// THE STOP is due once the task waits on the user and its session is listed with a process, idle in every read for
    /// SessionKeeper.StopAfter: one idle read can fall between two tool calls, so `task ask` followed by `usage alert`
    /// would be cut off between them (review, bug 2). Stopped once, it is not stopped again until the session is seen
    /// working (Petre's answer resumed it) or the task stops waiting; either clears Stopped, and with it Resting.
    /// </summary>
    public static InvestigationTick Ticked(UsageInvestigation record, Maybe<TaskItem> task, IReadOnlyCollection<ClaudeAgent> listed,
        Func<string, DateTimeOffset> idleSince, DateTimeOffset now)
    {
        if (!record.Started || task.HasNoValue) return new(record, Maybe<ClaudeAgent>.None);
        var sessions = task.Value.Sessions;
        var sessionId = sessions.Where(s => s.IsLive).MaxBy(s => s.Joined)?.Id
            ?? record.SessionId
            ?? (sessions.Count > 0 ? sessions[^1].Id : null);
        var known = record with { SessionId = sessionId };
        if (sessionId is null) return new(known, Maybe<ClaudeAgent>.None);
        var row = listed.TryFirst(agent => string.Equals(agent.SessionId, sessionId, StringComparison.OrdinalIgnoreCase));
        var waiting = task.Value.Status == TaskStatus.WaitingOnYou;
        // Working again, or no longer waiting: the stop is over, and a later question may be stopped in its turn.
        if (!waiting || row.Map(r => r.Busy).GetValueOrDefault(false)) return new(known with { Stopped = false }, Maybe<ClaudeAgent>.None);
        var due = !known.Stopped && row.HasValue && row.Value.HasProcess && !row.Value.Busy
            && now - idleSince(sessionId) >= SessionKeeper.StopAfter;
        return new(known, due ? row : Maybe<ClaudeAgent>.None);
    }
}

/// <summary>What one sessions poll makes of an investigation (<see cref="UsageInvestigations.Ticked"/>).</summary>
/// <param name="Record">The record as it now stands.</param>
/// <param name="Stop">The listed session to stop now, when one is due.</param>
public sealed record InvestigationTick(UsageInvestigation Record, Maybe<ClaudeAgent> Stop);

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
                // task link (task 26df738f): the brief's TaskLink.BriefLine sends the session to it to link a task it names.
                "task done", "task close", "task add", "task link", "usage alert", "usage-hold",
                // Task 3b07b250: Deskbar's own bugs it finds, reported unasked (SessionBriefing.InvestigatorReportLine).
                "report" }.Select(verb => $"Bash({shim} {verb}:*)"),
            $"Bash({shim} usage)",
            "Bash(claude agents --json)",
            "--disallowedTools", .. ManagerSession.InvestigatorDisallowedTools,
            "--", firstMessage,
        ];
    }

    /// <summary>
    /// The line the SessionStart hook gives the investigator in place of a task session's briefing: its session id, which
    /// every `task` and `usage alert` command it runs must carry, since it is joined to its task only once Deskbar finds it.
    /// </summary>
    // Two kinds of session start in the investigator's folder: the investigator and, since the usage audit (task
    // 1fa9d1fd), the audit's Haiku explainer, which must not be told it is the investigator (it would try `usage alert`).
    // The line fires before Deskbar has joined the session to its task, so it cannot tell them apart; the brief, the first
    // message, says which, and this line stays neutral.
    public static string SessionStartLine(string sessionId) =>
        $"Deskbar: this Claude Code session is {sessionId}, started by Deskbar for usage work (the usage investigator or the "
        + $"usage audit's explainer: your first message says which). Pass --session {sessionId} to every task command you run, except task close, which takes none, "
        + "and to usage alert if your first message gives you that command.";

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
            $"Call the Deskbar shim exactly as written here (full path, forward slashes, any quotes kept), never a variable: {shim}. Pass --session <your session id> (from the SessionStart line) to every task and usage alert command except task close, which takes none.",
            "",
            $"1. Read the digest: Deskbar's first line on your task, with `{shim} task show {id}`. It is code, not a guess: the window, "
            + "the spend by the road that woke each session, the top sessions with their transcripts, the cold reloads and the empty wakes.",
            "2. Check it against the transcripts of the top sessions. Read only their tails (Read with an offset near the end, about 200 "
            + "lines), never a whole file. For each, decide: did real work, reloaded and found nothing, looped, or was woken by a road that "
            + "should not have fired (a stall nudge to a session that was waiting on the usage limit, say). Timestamps tell more than sums.",
            $"   Also there: `{shim} usage` (the meter now), `{shim} task cost <id>`, `{shim} task costs`, "
            + $"`{shim} task costs --window` (each session's spend in the window now, sessions on no task included), `{shim} task family <id>`, "
            + $"`claude agents --json` (what runs now), `{shim} usage-hold` (whether the alarm holds Deskbar's own work, and why).",
            "3. Then one of two endings:",
            $"   - Nothing abnormal (real work the user started, say): `{shim} task status-line \"<one-line finding>\" --session <id>`, "
            + $"then `{shim} task done --session <id>`. No alert.",
            $"   - Something abnormal (waste, a loop, a Deskbar road that fired when it should not, spend from elsewhere): `{shim} task ask - --session <id>` "
            + "with, on stdin, what you found in a few lines and at most three numbered options for the user, for example \"stop the session of "
            + $"task X\" or \"add a task to fix the stall nudge\". While `usage-hold` says Deskbar's own work is held, one option is letting go "
            + $"of the hold now (it lets go by itself 30 minutes after the burst ends). Then `{shim} usage alert - --session <id>` with one short line on stdin: what "
            + "you found and the points it spent. Deskbar wakes the manager with it so the user hears; it is accepted once.",
            "4. Then stop.",
            "",
            "Never stop, resume or message another session, change a setting, edit a file, touch git, or change any task but your own. When the "
            + $"user answers, do exactly what they chose if it is one of: stop the named session (`{shim} task close <id> --stop-claude`) or "
            + $"add a backlog task with your findings (`{shim} task add - --session <id>`, a short title on stdin and the findings below a blank line), or let go of the hold "
            + $"(`{shim} usage-hold off`). Anything else, hand back to them with task ask.",
            // Task 26df738f: the memory investigator, briefed like this one, linked a task it added with a link it made
            // up (http://deskbar/task/<id>), which opened a dead browser tab. Both briefs now say how to link a task.
            TaskLink.BriefLine(shim),
            // Task 3b07b250: every briefing invites reports of Deskbar's own bugs.
            SessionBriefing.InvestigatorReportLine(shim),
        });
    }
}
