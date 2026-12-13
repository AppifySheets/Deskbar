using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// ONE LIVE CLAUDE CODE SESSION, AS `claude agents --json` LISTS IT. Design:
// docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md; the measurements are in
// docs/superpowers/notes/2026-11-23-claude-background-probes.md.
//
// The command prints a JSON array with one object per session Claude Code knows is alive. A row measured on this
// machine:
//
//   {"pid":35592,"id":"884c127f","cwd":"E:\\repos\\TaskSpaces","kind":"background","startedAt":1795424165340,
//    "sessionId":"884c127f-9633-40eb-bed7-593800bca40f","name":"Probe ...","status":"busy","state":"working"}
//
//   SessionId  sessionId: the full id, the same across a resume; it is how a task's session is matched to a row.
//   ShortId    id: the eight-character handle `claude attach` takes. Only background rows have one; an interactive row
//              (a terminal or VS Code tab somebody is sitting in) has no "id" and no "state", so this is Maybe.
//   Folder     cwd, kept exactly as given (the normalising happens where folders are compared, as for hook events).
//   Background kind == "background". A kind that is neither "interactive" nor "background" is still read, as not
//              background, so a kind added by a later Claude Code is listed rather than refused.
//   Busy       status == "busy". NOT proof of work: a session just resumed reports busy for up to 30 seconds while idle
//              (measured), so callers apply a grace before trusting it. Nor of a turn in flight: a session whose turn
//              ended with a background job of its own still running stays busy until the job ends (TurnOver).
//   State      state: "working", "done" or "blocked" on a background row; what TurnOver reads.
//   Waiting    status == "waiting": the session waits on a permission question or a dialog mid-turn (WaitsOnPrompt).
//   Name      name, or "" when the row has none.
//
// A finished background session (status "idle", state "done") is STILL listed, so presence in the list means "can be
// attached", never "is working".
//
// An unreadable list is a failure, not an empty list. Callers treat a failure as "cannot tell": nothing is ended and
// nothing is resumed, because an empty list would read as "every session died" and wake them all. Unknown fields are
// skipped; a row without a sessionId is an unknown shape and fails the whole parse.
public sealed record ClaudeAgent(string SessionId, Maybe<string> ShortId, string Folder, bool Background, bool Busy, string Name)
{
    /// <summary>
    /// startedAt (milliseconds since 1970), or none when the row has no number there. It tells the newest of several
    /// sessions in the manager's folder (ManagerSession.Next). An init property, so every agent built before it still is.
    /// </summary>
    public Maybe<DateTimeOffset> StartedAt { get; init; } = Maybe<DateTimeOffset>.None;

    /// <summary>
    /// state: "working", "done" or "blocked" on a background row, none on an interactive one (it has no such field). An
    /// init property for the same reason as StartedAt.
    /// </summary>
    public Maybe<string> State { get; init; } = Maybe<string>.None;

    /// <summary>
    /// Whether a process runs the session: the row has a "pid" (task daeaa26c). Claude Code goes on listing a background
    /// session whose process has ended, with no pid and no status (measured 2026-11-26, CLI 2.1.332: six task sessions
    /// whose last turns ended normally on 2026-11-25 were listed so the next morning, state "blocked"). Such a session
    /// cannot take a turn until something resumes or attaches it, and the comment waiter its last Stop started may still
    /// be running as an orphan, which claims a comment from the inbox and hands it to nobody (measured the same day: the
    /// six inboxes were emptied within a minute, no session reacted). True unless the row says otherwise, so every agent
    /// built before this still counts as running.
    /// </summary>
    public bool HasProcess { get; init; } = true;

    /// <summary>
    /// The row's "pid": the process running the session, or none when the row has no pid (an ended background session,
    /// HasProcess) or was built by hand. Open Claude finds an interactive session's window from it (SessionWindow, task
    /// 0045ddbf): the console or terminal holding the session is owned by this process or one above it.
    /// </summary>
    public Maybe<int> Pid { get; init; } = Maybe<int>.None;

    /// <summary>
    /// Whether its turn is over, even if the list calls it busy (task 607af1db). A background session whose turn has
    /// ended while a job of its own runs on (a Bash started with run_in_background, a Monitor) is listed
    /// status "busy" until that job ends, but its state is no longer "working" (measured 2026-11-26, CLI 2.1.332: a
    /// probe that started `sleep 240` in the background and ended its turn read busy/working during the turn and
    /// busy/done from the end of it until the sleep finished; a second, whose turn ended with a question, read
    /// busy/blocked instead, and both read busy/working again for the turn the job's end started). So busy alone cannot tell a turn in flight from a
    /// session that is only waiting on its own job; busy with a state of "done" or "blocked" is the second. A busy row
    /// with no state (interactive) counts as working, since nothing says otherwise.
    /// </summary>
    public bool TurnOver => !Busy || State.Match(state => state is "done" or "blocked", () => false);

    /// <summary>
    /// The row's status is "waiting": what `claude agents --json` shows while a permission question or a dialog waits
    /// mid-turn (measured in task 1e8c8b98's spike: "status":"waiting","waitingFor":"permission prompt","state":"blocked").
    /// An init property, so every agent built before it still is, not waiting.
    /// </summary>
    public bool Waiting { get; init; }

    /// <summary>
    /// Whether the session waits on the user mid-turn: a permission question or a dialog (status "waiting", so Busy is
    /// false). Stopping such a session throws the question away, so nothing that stops a "not busy" session may stop it
    /// (task 1e8c8b98: CommentWake, the manager's cold compaction).
    /// </summary>
    // STATUS, NOT STATE (task 7bd78518, 2026-12-05). This read state "blocked" alone until then, and state "blocked" is
    // also what a session shows when its last turn ENDED with a question: status "idle", state "blocked", at a plain
    // prompt with nothing waiting on screen (`claude logs`). Nearly every task session ends its turn with `task ask`, so
    // they all read as "waits on a prompt", and CommentWake never stopped and resumed one whose waiter had lapsed: the
    // comment went to an inbox nobody would read. Measured on task 4a2aae40: its session, resumed by Deskbar with no
    // prompt (so no turn, no Stop hook, no waiter), kept a reevaluate request, two user comments and a manager comment in
    // its inbox for over eight minutes, unanswered, while the list read idle/blocked. 24 of 36 listed sessions read
    // "blocked" that morning. Probed the same day (CLI on haiku, background sessions): an AskUserQuestion dialog lists as
    // "status":"waiting","waitingFor":"input needed","state":"blocked", and so does one opened while the session's own
    // run_in_background job still runs (status "waiting" wins over "busy"), so every dialog measured is still protected.
    public bool WaitsOnPrompt => Waiting;
}

/// <summary>
/// One good read of `claude agents --json` and when it was asked for (Deskbar task 38c80a1e). The list is handed on through
/// the UI thread, so a read can reach its listeners minutes after it was taken when that thread is held up (measured on
/// IT-PC094 on 2026-12-13: the control pipe stayed busy from 23:39:10 to 23:41:10). Whoever judges a session missing or
/// ended from the list must judge it as of ReadAt, not as of the moment the list arrives: a session that started after
/// ReadAt is simply not in it yet.
/// </summary>
public sealed record AgentsRead(IReadOnlyCollection<ClaudeAgent> Agents, DateTimeOffset ReadAt);

public static partial class ClaudeAgents
{
    /// <summary>
    /// Whether the list shows the session with a process running it (ClaudeAgent.HasProcess). A row with no process is an
    /// ended background session Claude Code goes on listing: it runs nothing, so it is resumed like an unlisted one, and
    /// a resume of it starts no copy.
    /// </summary>
    // TASK 7e59e27c (2026-12-01): the resume roads asked only "is it listed?". A session whose process had ended at 01:10
    // stayed listed with no pid, so every comment and wake for it until 09:50 was refused as "running or being resumed
    // already" and parked in an inbox nobody read, and a click on Open Claude attached a window straight to the row,
    // whose `claude attach` then woke the session itself beside Deskbar's own wake of it and failed ("Couldn't wake ...
    // this session is running in another terminal"). The resume, wake, compact, open and reopen roads in ClaudeSessions,
    // ClaudeTaskActions and ManagerActions (and ManagerSession.Next) ask this, or HasProcess, instead. The keeper's queue
    // (SessionKeeper.Plan, ClaudeSessions.Rechecked and StillWanted) still counts any listed session as running on
    // purpose: counting these rows as ended there would let the keeper wake every task session that ended this way.
    public static bool Runs(IEnumerable<ClaudeAgent> listed, string sessionId) =>
        listed.Any(agent => agent.SessionId == sessionId && agent.HasProcess);

    public static Result<IReadOnlyList<ClaudeAgent>> Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
                return Result.Failure<IReadOnlyList<ClaudeAgent>>("claude agents did not print a JSON array");

            // Every element must be an object with a session id, or the whole list is not trusted.
            var rows = root.EnumerateArray().Select(Row).ToList();
            return rows.Any(row => row.HasNoValue)
                ? Result.Failure<IReadOnlyList<ClaudeAgent>>("a row of claude agents has no session id")
                : Result.Success<IReadOnlyList<ClaudeAgent>>(rows.Select(row => row.Value).ToList());
        }
        catch (JsonException e)
        {
            return Result.Failure<IReadOnlyList<ClaudeAgent>>($"claude agents did not print JSON: {e.Message}");
        }
    }

    // The short id `claude --bg` prints on its "backgrounded · <id> · <name>" line, or nothing when it printed
    // something else (for example "Workspace not trusted", where no session was started).
    public static Maybe<string> ShortIdFromStart(string stdout) =>
        Backgrounded().Match(stdout) is { Success: true } match ? match.Groups[1].Value : Maybe<string>.None;

    static Maybe<ClaudeAgent> Row(JsonElement row) =>
        row.ValueKind == JsonValueKind.Object && Text(row, "sessionId") is { HasValue: true } session
            ? new ClaudeAgent(session.Value, Text(row, "id"), Text(row, "cwd").GetValueOrDefault(""),
                Text(row, "kind").GetValueOrDefault("") == "background", Text(row, "status").GetValueOrDefault("") == "busy",
                Text(row, "name").GetValueOrDefault("")) { StartedAt = Started(row), State = Text(row, "state"), Waiting = Text(row, "status").GetValueOrDefault("") == "waiting",HasProcess = row.TryGetProperty("pid", out var pid) && pid.ValueKind == JsonValueKind.Number, Pid = PidOf(row) }
            : Maybe<ClaudeAgent>.None;

    // "pid" as a whole number a process id can be; none when absent or anything else.
    static Maybe<int> PidOf(JsonElement row) =>
        row.TryGetProperty("pid", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var pid) && pid > 0
            ? pid
            : Maybe<int>.None;

    // startedAt as a moment, when it is a whole number of milliseconds a DateTimeOffset can hold; else none.
    static Maybe<DateTimeOffset> Started(JsonElement row) =>
        row.TryGetProperty("startedAt", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var ms)
            && ms is >= 0 and <= 253_402_300_799_999
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
            : Maybe<DateTimeOffset>.None;

    // A non-empty string field, or nothing.
    static Maybe<string> Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : Maybe<string>.None;

    // Any run of non-hex characters between the word and the id, not the literal "·": if the output is ever decoded
    // with the wrong code page the separator arrives as "Â·" (it did once, see ClaudeCli), and "Â" is a letter, so
    // \W would not cover it. The id must still be found.
    [GeneratedRegex(@"backgrounded[^0-9a-f]+([0-9a-f]{8})\b")]
    private static partial Regex Backgrounded();
}
