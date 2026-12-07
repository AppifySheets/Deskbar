using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A SESSION WAITING AT ITS START (Deskbar-reports #32, measured on 2026-12-04 on a colleague's Windows Server 2022 machine).
//
// WHAT HAPPENED. Every `claude --bg` session Deskbar started in one repository never ran. `claude agents` (the TUI) showed
// each under "Needs input" with "approve 8 new project MCP servers (sequential-thinking, serena...)": the repository's
// .mcp.json servers need a one-time approval, and a background session has no screen to ask on, so it waits for good.
// In `claude agents --json` such a row is state "blocked" with NO "pid" (ClaudeAgent.HasProcess false), and Claude Code
// never writes a transcript (.jsonl) for it. Setting `enableAllProjectMcpServers` did not get it past the question.
//
// WHAT DESKBAR DID WITH IT. Its start wait (ClaudeSessions.Found) looks for a row WITH a process (task 7e59e27c), so after
// twelve seconds it said "did not list it within 12 seconds", which was untrue (it was listed) and hid the cause. Worse,
// every comment on the task then found no session to resume (CommentWake asks for a transcript) and none running, so it
// started a new one (WakePlan.StartNew), which waited on the same question: eight sessions on one task.
//
// HOW IT IS TOLD APART. A row with no pid and state "blocked" is ALSO what an ordinary finished background session looks
// like (measured on Petre's machine: many such rows, ClaudeAgent.HasProcess), so the row alone proves nothing. What does:
//   * NO TRANSCRIPT AT ALL. A session that ever took a turn has one; a session that is listed but has never written a line
//     has not begun. Only a session Deskbar started gets onto a task without a transcript (its claim joins the listed row,
//     ClaudeSessions.Claim; the adopt rule needs a process, SessionKeeper.Adoptable; the hooks fire only for a session that
//     runs), so on a task this reads as "Deskbar started it and it never began". It needs no memory, so it holds across a
//     restart of Deskbar, which every release brings.
//   * A ROW THAT IS NOT OLD. Claude Code cleans old transcripts up, so a finished session from weeks ago can be listed with
//     no pid and no transcript, which is not a stuck start. A row whose StartedAt is more than a week old (RecentFor) is
//     never taken for one; a row with no StartedAt is judged by the other tests alone.
//   * And the row must still be listed with no process, not replaced by /clear and not ended by the user: once the question
//     is answered the session runs (a pid), and once it is stopped or ended it leaves the list.
//
// WHY THERE IS NO "RESUME" HALF. An earlier version also took a RESUMED session for waiting when its old transcript had not
// grown since Deskbar's resume wait gave up on it (a "mark" kept in memory). That swallowed comments on healthy tasks:
// `claude --bg --resume <id>` often forks the conversation into a NEW session id (the fork ClaudeSessions.NoteCopy writes a
// comment about, measured), so the original row stays listed with no pid and an unchanged transcript, got marked, and every
// later comment on the task was dropped. A resumed session has a transcript and cannot be told apart from such a fork, so
// the resume waits (ClaudeSessions.Listed) keep their original wording ("did not list it") and only a session with NO
// transcript is recognised. Do not bring the mark back.
//
// WHAT FOLLOWS (the callers): the start waits say the true reason (StartedLine, ManagerLine); while a task has such a
// session and none of its sessions runs (Of), a comment, Deskbar's own messages and keep-warm start or resume nothing on
// it, and the comment's road says that the session waits (CommentLine, WakePlan.WaitsAtStart; said again for a comment that
// comes ten minutes after the last time, CommentWaker); and Open attaches a window to it (ClaudeTaskActions.Open), which is
// where the question shows. The keeper already leaves a task with a listed session alone (SessionKeeper.Plan, "any of the
// task's sessions listed").
public static class WaitingAtStart
{
    /// <summary>
    /// The words every line about such a session carries, so a caller that only has the failure's text can tell it from
    /// any other start failure (<see cref="Says"/>; ClaudeTaskActions shows it without "Could not start a Claude session").
    /// </summary>
    public const string Marker = "waiting on a question before it can";

    /// <summary>How old a listed row may be and still count as a stuck start (see the header: transcript cleanup).</summary>
    public static readonly TimeSpan RecentFor = TimeSpan.FromDays(7);

    // How to answer it, said after each line. `claude agents` lists the session under "Needs input"; Enter on it shows the
    // question (measured on the report's machine).
    const string HowToAnswer =
        "If Open shows no question, run claude agents in a terminal, select the session and press Enter.";

    /// <summary>A task's start whose session is listed with no process after the wait (ClaudeSessions.Find).</summary>
    public static string StartedLine(string shortId, string folder) =>
        $"Claude started session {shortId} in {folder}, but it is {Marker} begin, such as approving the project's MCP servers or "
        + $"trusting the folder. Open it to answer; it joins the task once it runs. {HowToAnswer}";

    /// <summary>The manager's start (ClaudeSessions.RunAndFind), which belongs to no task.</summary>
    public static string ManagerLine(string id, string folder) =>
        $"Claude started session {id} in {folder}, but it is {Marker} begin, such as approving the project's MCP servers or "
        + "trusting the folder, so no window was opened on it. Run claude agents in a terminal, select the session and press Enter to answer.";

    /// <summary>
    /// What the thread says (again after ten minutes, CommentWaker) when a comment or one of Deskbar's messages finds the
    /// task's session waiting at its start (WakePlan.WaitsAtStart): nothing was sent and nothing else was started.
    /// </summary>
    public static string CommentLine(string sessionId) =>
        $"Session {sessionId} is still {Marker} begin, such as approving the project's MCP servers or trusting the folder, so the "
        + $"comment was not sent to Claude and no other session was started. Open it to answer; once it runs it can read the thread. {HowToAnswer}";

    /// <summary>Whether a failure's text is one of the lines above.</summary>
    public static bool Says(string text) => text.Contains(Marker, StringComparison.Ordinal);

    /// <summary>
    /// Whether the row started within <see cref="RecentFor"/> of <paramref name="now"/>. A row with no StartedAt counts as
    /// recent: nothing says it is old.
    /// </summary>
    public static bool Recent(ClaudeAgent row, DateTimeOffset now) =>
        row.StartedAt.Map(started => now - started <= RecentFor).GetValueOrDefault(true);

    /// <summary>
    /// At the end of a START wait that found no row with a process: whether the session is waiting at its start.
    /// <paramref name="row"/> is the session's row in the last list read (any row, with or without a process);
    /// <paramref name="transcriptExists"/> whether a transcript exists for it now. Listed with no process, recent, and no
    /// transcript (one written meanwhile means the session did run, however briefly, so it is not stuck on a question).
    /// </summary>
    public static bool AtWaitEnd(Maybe<ClaudeAgent> row, bool transcriptExists, DateTimeOffset now) =>
        !transcriptExists && row is { HasValue: true, Value.HasProcess: false } && Recent(row.Value, now);

    /// <summary>
    /// Whether <paramref name="session"/> waits at its start: not replaced by /clear, listed with no process and recent
    /// (<see cref="Recent"/>), and <paramref name="unbegun"/> (ClaudeSessions.Unbegun: no transcript at all) says it has not
    /// begun. Open asks this (ClaudeTaskActions).
    /// </summary>
    public static bool Waits(TaskSession session, IReadOnlyCollection<ClaudeAgent> listed, Func<TaskSession, bool> unbegun, DateTimeOffset now) =>
        !session.Replaced && !session.Moved
        && listed.Any(agent => agent.SessionId == session.Id && !agent.HasProcess && Recent(agent, now))
        && unbegun(session);

    /// <summary>
    /// The task's session that waits at its start, the newest by Joined, when none of the task's sessions runs; None
    /// otherwise. A session the user ended is left out (TaskSession.EndedByUser): his End is final until he opens it.
    /// While this has a value nothing may start or resume another session on the task (CommentWake.Plan, KeepWarm.Candidates).
    /// A session of the task that runs takes precedence: it can read the comment, so the usual roads apply.
    /// </summary>
    public static Maybe<TaskSession> Of(TaskItem task, IReadOnlyCollection<ClaudeAgent> listed, Func<TaskSession, bool> unbegun, DateTimeOffset now) =>
        task.Sessions.Any(session => ClaudeAgents.Runs(listed, session.Id))
            ? Maybe<TaskSession>.None
            : task.Sessions
                .Where(session => !session.EndedByUser && Waits(session, listed, unbegun, now))
                .OrderByDescending(session => session.Joined)
                .TryFirst();
}
