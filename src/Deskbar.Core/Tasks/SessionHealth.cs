using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tasks;

// WHY A TASK'S SESSION CANNOT BE REACHED: `task health [<id>]` (Deskbar-reports #37).
//
// The report's case: Deskbar started a session, Claude Code did not list it within the start wait, and the manager could
// not tell why, nor what Claude Code thought of the session. What is known about one is spread over five places, and none
// of them alone answers the question:
//   * the board's entry (TaskSession): ended by the user, moved to another task, replaced by /clear, on which machine;
//   * Claude Code's list (`claude agents --json`): a row with a process, a row without one, or no row at all;
//   * the Claude processes themselves, by their command lines (ClaudeSessionProcess): a session the list leaves out, or
//     lists with no process id, may well be running (both were measured on slow or Windows Server machines);
//   * Claude Code's own record of the background job (~/.claude/jobs/<short id>/state.json, HostedOutcome), which is
//     written whether or not the list shows the job;
//   * the files a resume needs: the transcript and the folder.
// For a session on a paired server, that server's last row stands in for all but the first.
//
// This file puts them together into one state and one sentence per session. It only reads: nothing here starts, ends or
// writes to a session, and it takes everything as values and delegates, so each case is a test.

/// <summary>One claude process whose command line names a session (ClaudeSessionProcess.SessionsIn).</summary>
public sealed record SessionProcess(int Pid, string SessionId);

/// <summary>
/// A start whose session Claude Code has not listed yet (ClaudeSessions' claims): the short id `claude --bg` printed, where
/// and when, and whether it still holds its task (LateListing.Holds).
/// </summary>
public sealed record UnlistedStart(string ShortId, string Folder, DateTimeOffset At, bool HoldsTask);

/// <summary>
/// What this PC knows of a paired server's session: the machine, whether the link to it is up, whether it has sent rows
/// since Deskbar started, and its row for the session (none when it keeps no record).
/// </summary>
public sealed record HostedHealth(string Machine, bool Connected, bool Heard, Maybe<HostedRow> Row);

/// <summary>A start a server refused: which machine, why, and since when.</summary>
public sealed record RefusedStartOn(string Machine, string Problem, DateTimeOffset At);

/// <summary>
/// The facts one answer is made from. <paramref name="Listed"/> is the list or why it could not be read, asked for at
/// <paramref name="ReadAt"/>. <paramref name="Processes"/> is none when they were not looked at.
/// </summary>
public sealed record HealthFacts(Result<IReadOnlyCollection<ClaudeAgent>> Listed, DateTimeOffset ReadAt, Maybe<IReadOnlyList<SessionProcess>> Processes)
{
    /// <summary>Why the list is an older one than was asked for ("Claude Code did not answer in time"), or none.</summary>
    public Maybe<string> Stale { get; init; }
    public Func<TaskSession, bool> TranscriptExists { get; init; } = _ => false;
    public Func<TaskSession, bool> FolderExists { get; init; } = _ => true;
    public Func<TaskSession, Maybe<DateTimeOffset>> LastActivity { get; init; } = _ => Maybe<DateTimeOffset>.None;
    /// <summary>Claude Code's own record of the background job with this short id.</summary>
    public Func<string, Maybe<HostedOutcome>> JobRecord { get; init; } = _ => Maybe<HostedOutcome>.None;
    public Func<TaskSession, Maybe<HostedHealth>> Hosted { get; init; } = _ => Maybe<HostedHealth>.None;
    public Func<Guid, IReadOnlyList<UnlistedStart>> Unlisted { get; init; } = _ => [];
    public Func<Guid, IReadOnlyList<RefusedStartOn>> Refused { get; init; } = _ => [];
}

/// <summary>
/// Where one session stands. <paramref name="State"/> is a word of <see cref="SessionHealth"/>'s; <paramref name="Why"/> the
/// sentence that explains it; <paramref name="Reachable"/> whether a comment gets to it as things are, by itself or by
/// resuming it.
/// </summary>
public sealed record SessionCondition(string State, bool Reachable, string Why)
{
    /// <summary>The claude processes that run it: the list's pid, and every process that names it.</summary>
    public IReadOnlyList<int> Pids { get; init; } = [];
}

/// <summary>The last thing a task's thread says went wrong with starting or resuming a session on it.</summary>
/// <param name="JoinedSince">A session joined the task after it, so it may be settled.</param>
public sealed record StartTrouble(DateTimeOffset At, string Text, bool JoinedSince);

public static class SessionHealth
{
    // The states, as the command prints them.
    public const string Working = "working";
    public const string Idle = "idle";
    public const string Starting = "starting";
    public const string WaitsAtStart = "waiting-at-start";
    public const string WaitsOnQuestion = "waiting-on-question";
    public const string NotListed = "running-not-listed";
    public const string Ended = "ended";
    public const string EndedByUser = "ended-by-user";
    public const string Lost = "lost";
    public const string Moved = "moved";
    public const string Replaced = "replaced";
    public const string ServerAway = "server-away";
    public const string Unknown = "unknown";

    /// <summary>Where <paramref name="session"/> stands (see the header).</summary>
    public static SessionCondition Of(TaskSession session, HealthFacts facts, DateTimeOffset now)
    {
        var row = facts.Listed.Match(list => list.TryFirst(agent => agent.SessionId == session.Id), _ => Maybe<ClaudeAgent>.None);
        var pids = session.Hosted ? [] : PidsOf(session.Id, row, facts);
        // What the board says ends the question, whatever Claude Code goes on listing. A process that still runs is named,
        // since that is what an End that did not work leaves behind.
        var still = pids.Count > 0 ? $" Its Claude process still runs (pid {string.Join(", ", pids)})." : "";
        var condition =
            session.Moved ? new SessionCondition(Moved, false, "It joined another task and is that task's session now.")
            : session.Replaced ? new(Replaced, false, "/clear replaced it with a new session.")
            : session.EndedByUser ? new(EndedByUser, false, $"You ended it, so nothing wakes it until you open it.{still}")
            : session.Hosted ? OnServer(facts.Hosted(session))
            : Here(session, row, pids, facts, now);
        return condition with { Pids = pids };
    }

    static SessionCondition Here(TaskSession session, Maybe<ClaudeAgent> row, IReadOnlyList<int> pids, HealthFacts facts, DateTimeOffset now)
    {
        if (row is { HasValue: true, Value: { HasProcess: true } agent })
        {
            var running = agent.WaitsOnPrompt ? new SessionCondition(WaitsOnQuestion, true, "It waits on a permission question or a dialog; a comment is read once that is answered.")
                // A process and no transcript: Claude Code writes the file only once the first turn begins, and a comment
                // picks no session without one (CommentWake.Chosen).
                : !facts.TranscriptExists(session) ? new(Starting, false, "It runs, but has not begun its first turn: there is no transcript yet, and until there is a comment does not reach it.")
                : !agent.TurnOver ? new(Working, true, "Claude Code lists it at work on a turn.")
                : new(Idle, true, agent.Busy ? "Its turn is over; a background job of its own still runs." : "Its turn is over and it waits for the next message.");
            // A comment asks for the folder too (ClaudeSessions.Resumable), even of a session that runs.
            return running.Reachable && !facts.FolderExists(session)
                ? running with { Reachable = false, Why = $"{running.Why} Its folder {session.Folder} is gone, so a comment does not reach it." }
                : running;
        }

        // Before the processes: a session stuck on its start question has one, which the list leaves out (measured,
        // HostedBook.Seen's "THE WAITING CASE"). Claude Code's job record tells it from one that died at its start.
        if (row.HasValue && WaitingAtStart.Waits(session, [row.Value], s => !facts.TranscriptExists(s), now)
            && !facts.JobRecord(ShortOf(session.Id)).Map(job => job.IsFinal).GetValueOrDefault(false))
            return new(WaitsAtStart, false, "Claude Code lists it with no process and it never wrote a transcript, so it waits on a question before it can begin, "
                + $"such as approving the project's MCP servers or trusting the folder. Open it to answer.{(pids.Count > 0 ? $" Its process is pid {string.Join(", ", pids)}." : "")}");

        // The processes are the witness the list is not (see the header).
        if (pids.Count > 0)
            return new(NotListed, false, $"A Claude process runs it (pid {string.Join(", ", pids)}), but Claude Code "
                + (facts.Listed.IsFailure ? "could not give its list of sessions." : row.HasValue ? "lists it with no process." : "does not list it."));

        if (facts.Listed.IsFailure) return new(Unknown, false, $"Claude Code's list of sessions could not be read: {OneLine(facts.Listed.Error)}");

        // Nothing runs it. What is left to resume decides whether a comment brings it back (ClaudeSessions.Resumable).
        var gone = facts.Processes.HasValue ? "No process runs it" : row.HasValue ? "Claude Code lists it with no process" : "Claude Code does not list it";
        return !facts.TranscriptExists(session) ? new(Lost, false, $"{gone} and it has no transcript, so there is nothing to resume.")
            : !facts.FolderExists(session) ? new(Lost, false, $"{gone} and its folder {session.Folder} is gone, so it cannot be resumed.")
            : new(Ended, true, $"{gone}. Its transcript is there, so a comment resumes it.");
    }

    static SessionCondition OnServer(Maybe<HostedHealth> known)
    {
        if (!known.TryGetValue(out var server)) return new(Unknown, false, "It runs on a paired server this PC knows nothing about now.");
        if (!server.Connected) return new(ServerAway, false, $"It runs on {server.Machine}, which is not connected.");
        if (!server.Heard) return new(Unknown, false, $"{server.Machine} is connected but has not said yet which sessions it runs.");
        if (!server.Row.TryGetValue(out var row)) return new(Lost, false, $"{server.Machine} keeps no record of it any more.");
        return row.State switch
        {
            HostedState.Running when HostedBook.Waits(row.Problem) => new(WaitsAtStart, false, $"On {server.Machine}: {row.Problem}"),
            HostedState.Running when row.Waiting == true => new(WaitsOnQuestion, true, $"It waits on a permission question or a dialog on {server.Machine}."),
            HostedState.Running when row.Busy => new(Working, true, $"{server.Machine} lists it at work."),
            HostedState.Running => new(Idle, true, $"{server.Machine} lists it idle."),
            HostedState.Starting => new(Starting, false, $"{server.Machine} is still starting it."),
            HostedState.Refused => new(Lost, false, $"{server.Machine} did not start it: {row.Problem ?? "it gave no reason"}"),
            // The server still keeps the record, so it can resume the session for a comment.
            _ => new(Ended, true, $"It ended on {server.Machine}{Outcome(row.Outcome)}. A comment resumes it there."),
        };
    }

    static string Outcome(HostedOutcome? outcome) =>
        outcome is null ? "" : $" ({outcome.State}{(outcome.Detail is { Length: > 0 } detail ? $": {OneLine(detail)}" : "")})";

    /// <summary>What became of a start Claude Code has not listed yet (UnlistedStart).</summary>
    public static SessionCondition Of(UnlistedStart start, HealthFacts facts, DateTimeOffset now)
    {
        // The claim goes only when Deskbar's own poll sees the row, so the list read for this answer may show it already.
        if (facts.Listed.Match(list => list.TryFirst(agent => agent.ShortId.GetValueOrDefault("") == start.ShortId || IsShort(start.ShortId, agent.SessionId)),
                _ => Maybe<ClaudeAgent>.None).TryGetValue(out var row)
            && Of(new TaskSession(row.SessionId, start.Folder, start.At, Maybe<DateTimeOffset>.None), facts, now) is var listed)
            return listed with { Why = $"Claude Code lists it now, and it joins the task at Deskbar's next read. {listed.Why}" };
        // Only the short id is known, which is how the full id begins.
        var pids = facts.Processes.Map(all => all.Where(p => IsShort(start.ShortId, p.SessionId))
            .Select(p => p.Pid).Distinct().ToArray()).GetValueOrDefault([]);
        var next = start.HoldsTask
            ? " It joins the task when Claude Code lists it; until then nothing else is started."
            : " It joins the task if Claude Code ever lists it; the task can be started again.";
        return new SessionCondition(pids.Length > 0 ? NotListed : facts.Processes.HasValue ? Lost : Unknown, false,
            (pids.Length > 0 ? $"Claude started it and its process runs (pid {string.Join(", ", pids)}), but Claude Code does not list it yet."
                : facts.Processes.HasValue ? "Claude said it started it, but Claude Code does not list it and no process runs it, so it most likely died at its start."
                : "Claude said it started it, but Claude Code does not list it yet.") + next) { Pids = pids };
    }

    static bool IsShort(string shortId, string sessionId) => sessionId.StartsWith(shortId, StringComparison.OrdinalIgnoreCase);

    /// <summary>The short id of a session, as `claude --bg` prints it: how the full one begins.</summary>
    public static string ShortOf(string sessionId) => sessionId[..Math.Min(8, sessionId.Length)];

    /// <summary>
    /// The task's latest line about a start or a resume that went wrong, none when there is none. Read from the thread,
    /// which every start's failure reaches, a server's included, and which outlives a restart of Deskbar (each release is
    /// one), as a record in memory would not.
    /// </summary>
    public static Maybe<StartTrouble> TroubleOf(TaskItem task) =>
        task.Comments.Where(c => c.ByDeskbar && IsTrouble(c.Markdown)).OrderByDescending(c => c.At).TryFirst()
            .Map(c => new StartTrouble(c.At, c.Markdown, task.Sessions.Any(s => s.Joined > c.At)));

    // How Deskbar's lines about a failed start or resume read: ClaudeTaskActions.StartFailed and its siblings,
    // ClaudeSessions' waiting starts and resumes, the pickup, the scheduled runs, the investigators and a server's refusal.
    // Not SessionKeeper.ResumeFailed: that question follows "Could not resume this session", which has the reason.
    static readonly IReadOnlyList<string> TroubleWords =
    [
        "Could not start ", "could not start a Claude session", " did not start",
        "The start that waited", "Could not resume this session", "No session of this task can be resumed", "could not be resumed", "was not resumed", "Claude Code did not list it", "was not restarted",
        SessionKeeper.LoopGaveUp, SessionKeeper.TranscriptGone, SessionKeeper.NoFolder,
    ];

    static bool IsTrouble(string text) =>
        LateListing.Says(text) || WaitingAtStart.Says(text) || text.StartsWith(TrustQuestion.Opening, StringComparison.Ordinal)
        || TroubleWords.Any(words => text.Contains(words, StringComparison.Ordinal));

    /// <summary>
    /// Whether <paramref name="task"/> belongs in the answer for the whole board, which lists only what needs a look: a
    /// start that is not listed yet; or, when no session of it can be reached, a start a server refused, a failed start or
    /// resume no session followed, or a task being worked on. A finished or backlog task whose old session is gone is as
    /// it should be, and so is a task with one good session, whatever its thread says went wrong before.
    /// </summary>
    // The thread alone does not decide: "launched nothing: session X is already running", a move that was refused and a
    // skipped scheduled run are all such lines, over a session that works on.
    public static bool NeedsALook(TaskItem task, HealthFacts facts, DateTimeOffset now)
    {
        if (!task.IsOpen) return false;
        if (facts.Unlisted(task.Id).Count > 0) return true;
        var failed = facts.Refused(task.Id).Count > 0 || TroubleOf(task) is { HasValue: true, Value.JoinedSince: false };
        var sessions = Current(task);
        if (!failed && (sessions.Count == 0 || task.Status is not (TaskStatus.InProgress or TaskStatus.WaitingOnYou))) return false;
        return sessions.All(session => Of(session, facts, now) is var condition && !condition.Reachable
            && (failed || condition.State != EndedByUser)
            // A start still coming up is no trouble for its first minutes.
            && !(condition.State == Starting && LateListing.Holds(session.Joined, now)));
    }

    // The sessions a comment may go to, in CommentWake.Chosen's order: live first, then the newest. A few are enough, and a
    // repeating task's hundreds would each cost a look for a transcript that is gone.
    static IReadOnlyList<TaskSession> Current(TaskItem task) =>
        task.Sessions.Where(s => !s.Moved && !s.Replaced).OrderByDescending(s => s.IsLive).ThenByDescending(s => s.Joined).Take(5).ToArray();

    static IReadOnlyList<int> PidsOf(string sessionId, Maybe<ClaudeAgent> row, HealthFacts facts) =>
        row.Bind(agent => agent.Pid).Match(pid => new[] { pid }, () => [])
            .Concat(facts.Processes.GetValueOrDefault([]).Where(p => string.Equals(p.SessionId, sessionId, StringComparison.OrdinalIgnoreCase)).Select(p => p.Pid))
            .Distinct().ToArray();

    static string OneLine(string text) =>
        string.Join(" ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
