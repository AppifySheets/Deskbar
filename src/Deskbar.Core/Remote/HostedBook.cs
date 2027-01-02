using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// One session this PC runs for a task on the paired client (plan docs/superpowers/plans/2026-12-10-remote-sessions-step3.md,
// PR B). TaskId is the CLIENT's task id; this PC has no task for it. State is one of HostedState. Since is when the state
// last changed; for a starting record it also names the attempt, so a late outcome of an earlier attempt is not applied to
// a newer one (Attempt).
public sealed record HostedSession(
    Guid TaskId, string State, string? ShortId, string? SessionId, string Folder, string Title, string? Problem, DateTimeOffset Since)
{
    // Busy as of the last poll.
    public bool Busy { get; init; }

    // When a poll of `claude agents` last listed the session with a process; an ended verdict waits ListLag past it.
    public DateTimeOffset? LastListed { get; init; }

    // Task 12bb31f2: the session runs in a worktree of the task's own (HostedFolder.Fresh), which the server removes once
    // this record is gone and the folder holds nothing origin lacks (RemoteHosting.RemoveFresh). False in a book written
    // before it, so no older folder is ever removed.
    public bool Fresh { get; init; }

    // Deskbar task 09fe9147: the folder the task's record before this start named, so a start finds the work its own earlier
    // session left in a shared worktree (RemoteHosting.Prepare). Null for a first start and in a book written before it.
    public string? PreviousFolder { get; init; }

    // Deskbar task e88e67d0 (report #93): the start resumes a session moved here (StartHosted.Resume). While its new
    // process comes up, `claude agents` lists the resumed session's row with no process, so for ResumeGrace after the
    // start the book does not read that row as ended (Seen). False in a book written before it: no grace, as before.
    public bool Resumed { get; init; }

    // Deskbar task e88e67d0 (bug 2): when an End or a Leave act ended the session (HostedBook.EndedByAct). A poll whose list
    // was read just before the kill still shows the process; within ActSettle of the end that row does not bring the record
    // back to running (Seen). Null for every other end.
    public DateTimeOffset? EndedByAct { get; init; }
}

// One row of `claude agents` as the book needs it.
public sealed record ListedSession(string? ShortId, string SessionId, bool Busy, bool HasProcess);

// The server's records of hosted sessions, saved as remote\hosted.json in the state folder. Pure: every change returns a
// new book, and the App saves it. The rules the review asked for (plan, R2 and R12) live here so they are tested:
// - a start is recorded before any work, so a repeat of the same StartHosted (the client re-sends until it sees a row)
//   finds it and changes nothing, and two starts of one task cannot run at once;
// - an ended or refused record is replaced by a new start;
// - every record goes into the rows, ended and refused included, so the client can tell "ended" from "not sent".
public sealed record HostedBook(ValueList<HostedSession> Sessions)
{
    public static readonly HostedBook Empty = new([]);

    // How long a session may be missing from `claude agents` before it counts as ended: the list can lag a fresh start
    // by a few seconds (ClaudeSessions.Found polls up to 12 s for it) and a single poll can miss a row (the keeper's own
    // ListedFor debounce), so one absent poll proves nothing.
    public static readonly TimeSpan ListLag = TimeSpan.FromMinutes(2);

    // A start that never got as far as a short id in this long (a clone of a big repo, then claude) is taken for failed,
    // so the client's re-send can start it again instead of waiting forever on a start that died with the process.
    public static readonly TimeSpan StartLimit = TimeSpan.FromMinutes(15);

    // Refused records are kept this long for the client to see, then dropped, unless still listed. Also the age past which
    // a job that never wrote its last state no longer counts as waiting at its start (WaitsAtStart).
    public static readonly TimeSpan KeepEnded = TimeSpan.FromDays(1);

    // ENDED RECORDS ARE KEPT A WEEK (Deskbar task a72cc5e5). The client sends a comment or one of Deskbar's own messages to a
    // hosted session only while this book still names it (HostedActSender.Refusal), and the server then resumes it in its
    // folder. Dropped after a day, as refused ones are, a task whose session ended on the server on a Friday could not be
    // reached on the Monday: on 2026-12-14 three tasks whose pull requests had merged two days earlier answered the
    // manager's comment with "This task's last Claude session ran on the other PC and has ended, so the comment was not
    // sent", and the stalled ask had handed them back as "could not be reached", while each session's transcript and
    // worktree were still on IT-PC094 and a resume would have carried the work on. A week matches how long the server
    // keeps the client's copy of the task (RemoteHosting.KeepMirrored). A fresh worktree goes with its record
    // (RemoteHosting.RemoveFresh), so it now stays a week too, still only when it holds nothing origin lacks.
    public static readonly TimeSpan KeepEndedRecord = TimeSpan.FromDays(7);

    // How long a finished record stays: a week for an ended session, which a comment can still resume, a day for anything
    // else (a refused start, which has nothing to resume).
    public static TimeSpan KeptFor(HostedSession record) => record.State == HostedState.Ended ? KeepEndedRecord : KeepEnded;

    // Deskbar task e88e67d0 (report #93, measured on IT-PC094 on 2026-12-13): a resumed session is listed with no process
    // until its new process shows (ClaudeSessions says the same of a local resume). A moved session's resume was read as
    // ended at 11:31:26 and was running with a process at 11:31:50, and the client gave the move up in between. A resumed
    // record that was never listed with a process stays running this long after its start, then ends as before.
    public static readonly TimeSpan ResumeGrace = TimeSpan.FromMinutes(2);

    // How long after an End or a Leave act a listed process is taken for the poll that read the list before the kill.
    public static readonly TimeSpan ActSettle = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The task's record ended by an End or a Leave act that worked (Deskbar task e88e67d0, bug 2), while it is still the
    /// running record the act was checked against. It used to stay running until the session had been missing from the list
    /// for ListLag, refusing every new start of the task for two minutes meanwhile.
    /// </summary>
    public HostedBook EndedByAct(Guid taskId, HostedSession ended, DateTimeOffset now) =>
        Change(taskId, s => s.State == HostedState.Running && s.Since == ended.Since && s.ShortId == ended.ShortId
            ? s with { State = HostedState.Ended, Busy = false, Problem = Waits(s.Problem) ? null : s.Problem, Since = now, EndedByAct = now }
            : s);

    /// <summary>
    /// An ended record whose session has just sent its own SessionStart through this PC (Deskbar-reports #121): running
    /// again from now, as a resume coming up (Resumed, no LastListed), so Seen gives it ResumeGrace before a row without a
    /// process ends it. Every other record is left as it is, and so is a book with none to change. A record an End or Leave
    /// act ended within ActSettle is left ended too: a SessionStart then is the killed process's, already on its way
    /// (review of the fix), and reviving it would refuse every new start of the task for ResumeGrace.
    /// </summary>
    // WHY THE HOOK AND NOT THE NEXT POLL. A comment resumes an ended hosted session on this PC; its SessionStart goes to the
    // client, which puts the session back on its task (RemoteControl.Rejoined). But `claude agents` lists a resumed
    // session with no process for some seconds (see ResumeGrace), so the next poll left this record Ended, and the rows
    // that followed told the client the session had ended: HostedStarts ended the entry it had just rejoined, and the
    // session's `task` commands were refused with "has no open task" until a later poll saw the process and the client
    // joined it again. Measured on IT-PC094 on 2026-12-15: resumed 17:30:10, refused at 17:30:24, back after a manual
    // `task join` at 17:30:29. A session that sends a hook is running, whatever the list says yet.
    public HostedBook StartedAgain(string sessionId, DateTimeOffset now) =>
        new(Sessions.Select(s => s.State == HostedState.Ended && Names(s, sessionId)
                && !(s.EndedByAct is { } endedAt && now - endedAt < ActSettle)
            ? s with
            {
                State = HostedState.Running, SessionId = sessionId, Busy = false, LastListed = null, Resumed = true, EndedByAct = null,
                Since = now,
            }
            : s).ToValueList());

    /// <summary>
    /// The record of job <paramref name="job"/> (its short id) with the conversation a /clear began in it (Deskbar task
    /// 5d29f42c). The same book when no record has that job or it names the conversation already.
    /// </summary>
    // Without it the book learned the new id only at the next poll, up to 15 s later, and until then the session's hooks
    // and `task` commands were taken for a session of this PC's own. Since moves, so a list read before the /clear, which
    // still names the old conversation, does not put it back (Seen, "A LIST OLDER THAN THE RECORD").
    public HostedBook Cleared(string job, string sessionId, DateTimeOffset now) =>
        new(Sessions.Select(s => s.State is HostedState.Running or HostedState.Ended && s.SessionId != sessionId
                && string.Equals(s.ShortId, job, StringComparison.OrdinalIgnoreCase)
            ? s with { SessionId = sessionId, Since = now }
            : s).ToValueList());

    // Whether the record is the session's, by its full id or by its short id as a prefix (as TaskOf matches).
    static bool Names(HostedSession s, string sessionId) =>
        s.SessionId == sessionId || (s.ShortId is { Length: > 0 } sid && sessionId.StartsWith(sid, StringComparison.OrdinalIgnoreCase));

    public Maybe<HostedSession> Of(Guid taskId) => Sessions.FirstOrDefault(s => s.TaskId == taskId).AsMaybe();

    // The record of a session a client asks about, not a refused one. By its task, and when that finds nothing by the
    // session's full id alone: the client's task may have been deleted and made anew for the session under another id
    // (TaskItem.FormerIds, Deskbar-reports #181), while the record keeps the id the start named.
    public Maybe<HostedSession> Of(Guid taskId, string sessionId) =>
        Of(taskId).Where(s => s.State != HostedState.Refused && Names(s, sessionId))
            .Or(() => Sessions.FirstOrDefault(s => s.State != HostedState.Refused && s.SessionId == sessionId).AsMaybe());

    // Whether a StartHosted for this task should start anything: only when there is no record, or the record is over.
    public bool WantsStart(Guid taskId) =>
        Of(taskId).Match(s => s.State is HostedState.Ended or HostedState.Refused, () => true);

    // Adds or replaces the task's record.
    public HostedBook With(HostedSession session) =>
        new(Sessions.Where(s => s.TaskId != session.TaskId).Append(session).ToValueList());

    // The task's record changed by f, if there is one.
    public HostedBook Change(Guid taskId, Func<HostedSession, HostedSession> f) =>
        new(Sessions.Select(s => s.TaskId == taskId ? f(s) : s).ToValueList());

    // The task's record changed by f only while it is still the starting attempt that began at `attempt` (review finding
    // 6): a start the StartLimit gave up on, and that the client then started again, must not be overwritten when the
    // first attempt finishes late.
    public HostedBook Attempt(Guid taskId, DateTimeOffset attempt, Func<HostedSession, HostedSession> f) =>
        Change(taskId, s => s.State == HostedState.Starting && s.Since == attempt ? f(s) : s);

    // Whether a session of this PC's `claude agents` list is one of ours, by full or short id, in any state while the
    // record lasts: an ended session that shows up again (a flickering list, a resume) is still not this PC's to adopt.
    // Never by folder: the person may run their own sessions under the same root (plan, R4). A session id that starts
    // with a record's short id is that session too, as ClaudeSessions matches them: a hook carries the full id from the
    // session's first second, while the record learns it only at the next poll.
    public bool IsHosted(string? sessionId, string? shortId) =>
        Sessions.Any(s => (sessionId is not null && s.SessionId == sessionId)
            || (shortId is not null && s.ShortId == shortId)
            || (sessionId is not null && s.ShortId is { Length: > 0 } sid && sessionId.StartsWith(sid, StringComparison.OrdinalIgnoreCase)));

    // The client's task a hosted session runs for, matched as IsHosted matches (step 4: a hook or command of that session
    // is carried to that task). None for every session this PC does not host.
    public Maybe<Guid> TaskOf(string sessionId) =>
        Sessions.FirstOrDefault(s => s.SessionId == sessionId
            || (s.ShortId is { Length: > 0 } sid && sessionId.StartsWith(sid, StringComparison.OrdinalIgnoreCase))) is { } found
            ? found.TaskId
            : Maybe<Guid>.None;

    /// <summary>
    /// The Problem of a running record whose session waits on a question at its start (Deskbar task d077ef48). It carries
    /// WaitingAtStart.Marker, so the client tells it from any other problem with WaitingAtStart.Says.
    /// </summary>
    public const string WaitingProblem =
        "It is " + WaitingAtStart.Marker + " begin, such as approving the project's MCP servers or trusting the folder. "
        + "Open Claude on it on this PC to answer.";

    /// <summary>Whether a record's Problem says its session waits on a question at its start.</summary>
    public static bool Waits(string? problem) => problem is not null && WaitingAtStart.Says(problem);

    /// <summary>
    /// The files' half of the waiting test (Seen's waitsAtStart), for a session listed with no process: this job has written
    /// NO transcript (none at all, or one last written before the job began, see below), its job record exists and is not
    /// final (a finished job's record says done, stopped or failed; HostedOutcome.IsFinal), and the job began within
    /// KeepEnded, so a job that died without writing its last state is not taken for a waiting one for ever.
    /// </summary>
    /// <remarks>
    /// <paramref name="transcriptWritten"/> is when the session's transcript was last written, none when it has none.
    /// A FRESH start that waits has no transcript. A MOVED session (SessionMover, "Restart on") always has one: its
    /// conversation is copied here before `claude --bg --resume` runs. So "no transcript" alone read every moved session
    /// that stopped at a start question as ended once ResumeGrace ran out (Deskbar task 64568c3b, IT-PC094 2026-12-14: the
    /// job began 13:36:42 UTC, its record said "stuck on a startup dialog", the copied transcript was last written
    /// 13:36:16, and the row ended at 13:38:56, so the client gave the move up while the session sat at the question).
    /// What tells "has not begun" for both is the same: nothing in the transcript is newer than the job. A session that
    /// took a turn in this job wrote to its transcript after the job began.
    /// </remarks>
    public static bool WaitsAtStart(Maybe<HostedOutcome> job, Maybe<DateTimeOffset> jobBegan, Maybe<DateTimeOffset> transcriptWritten, DateTimeOffset now) =>
        job is { HasValue: true, Value.IsFinal: false }
        && jobBegan.HasValue
        && now - jobBegan.Value <= KeepEnded
        && transcriptWritten.Map(written => written < jobBegan.Value).GetValueOrDefault(true);

    // A poll of `claude agents`. A record whose session is listed with a process is running (again, if it had ended) and
    // learns its session id and busy state; listed without one, its process is gone and it has ended, UNLESS
    // `waitsAtStart` says the session waits on a question at its start; missing for ListLag past its last listing (or its
    // start), it has ended. A start stuck past StartLimit is refused. Finished records go after KeptFor (a week for an
    // ended one, a day for a refused one) unless their session is still listed.
    //
    // THE WAITING CASE (Deskbar task d077ef48, measured on IT-PC094 on 2026-12-13 with CLI 2.1.346). A hosted start in a
    // repo whose .mcp.json servers were never approved on the server stops at Claude Code's approval question: its process
    // runs, but `claude agents --json` lists it with no "pid" (as Deskbar-reports #32 found for local starts, WaitingAtStart),
    // its job record says "stuck on a startup dialog" with a state that is not final, and it has no transcript (or, moved here, only one older than its job: WaitsAtStart). Read as
    // ended, the client saw nothing running, the session was idle on the server for hours, and nobody was asked anything.
    // It stays running instead, with WaitingProblem, so both PCs count it and the server's own panel offers Open Claude on
    // it, which is where the question is answered. The test itself (no transcript written by the job, a job record that is not final, a recent
    // start) needs files, so the caller makes it (RemoteHosting.WaitsAtStart); it is asked only of a row with no process.
    //
    // A LIST OLDER THAN THE RECORD (Deskbar task 38c80a1e, IT-PC094 on 2026-12-13). `readAt` is when the list was asked for
    // (AgentsRead.ReadAt); `now` is when it is handled. They differ when the UI thread, which hands the list on, is held
    // up: a list read at 23:38:5x, just before a hosted start finished, came through only after a two-minute jam ended
    // around 23:41:10. The new session was not in it, `now` was past ListLag since the start, and the running record ended.
    // The client gave the start up ("its session on IT-PC094 ended before it was seen running"), and the next poll, 15 s
    // later, found the session running all along. So a record that changed after the list was read (its Since is later
    // than readAt) is left as it is: the list cannot speak for it. And a session is missing for ListLag as of readAt.
    // Without readAt (the tests, a caller that does not know) the list counts as read now, as before.
    public HostedBook Seen(IReadOnlyCollection<ListedSession> listed, DateTimeOffset now,
        Func<HostedSession, ListedSession, bool>? waitsAtStart = null, DateTimeOffset? readAt = null)
    {
        var waits = waitsAtStart ?? ((_, _) => false);
        var at = readAt ?? now;
        ListedSession? RowOf(HostedSession s) =>
            listed.FirstOrDefault(l => (s.ShortId is not null && l.ShortId == s.ShortId) || (s.SessionId is not null && l.SessionId == s.SessionId));

        HostedSession Next(HostedSession s) => (s.State, RowOf(s)) switch
        {
            // Just ended by an act: a process in this list is one the kill has since taken (see EndedByAct).
            (HostedState.Ended, { HasProcess: true }) when s.EndedByAct is { } endedAt && now - endedAt < ActSettle => s,
            // Running with a process: whatever problem it waited on is over (an answered start question).
            (HostedState.Running or HostedState.Ended, { HasProcess: true } row) =>
                s with { State = HostedState.Running, SessionId = row.SessionId, Busy = row.Busy, LastListed = at,
                    Problem = Waits(s.Problem) ? null : s.Problem,
                    Since = s.State == HostedState.Running ? s.Since : now },
            // Listed with no process, but waiting on a question at its start: still running, with the question as its
            // problem. An ended record comes back too (one a version without this rule ended), from now.
            (HostedState.Running or HostedState.Ended, { HasProcess: false } row) when waits(s, row) =>
                s with { State = HostedState.Running, SessionId = row.SessionId, Busy = false, LastListed = at, Problem = WaitingProblem,
                    Since = s.State == HostedState.Running ? s.Since : now },
            // A resume still coming up (ResumeGrace): its row has no process yet, which is not an end. Once it was listed with
            // a process (LastListed), a row without one is an end again.
            (HostedState.Running, { HasProcess: false }) when s.Resumed && s.LastListed is null && now - s.Since <= ResumeGrace => s,
            (HostedState.Running, { } row) =>
                s with { State = HostedState.Ended, SessionId = row.SessionId, Busy = false, Problem = Waits(s.Problem) ? null : s.Problem, Since = now },
            (HostedState.Running, null) when at - (s.LastListed ?? s.Since) > ListLag =>
                s with { State = HostedState.Ended, Busy = false, Problem = Waits(s.Problem) ? null : s.Problem, Since = now },
            (HostedState.Starting, _) when now - s.Since > StartLimit =>
                s with { State = HostedState.Refused, Problem = "The start did not finish on the server.", Since = now },
            _ => s,
        };

        // A record that is not starting and changed after the list was read is not judged by it (see above). A starting
        // one still is: its only rule is StartLimit, which is about time, not about the list.
        HostedSession Judged(HostedSession s) => s.State != HostedState.Starting && s.Since > at ? s : Next(s);

        return new(Sessions
            .Select(Judged)
            .Where(s => s.State is HostedState.Starting or HostedState.Running || RowOf(s) is not null || now - s.Since <= KeptFor(s))
            .ToValueList());
    }

    /// <summary>Why a start this PC's Deskbar closed in the middle of is refused; the client reads it as "not now" (StartRefusals).</summary>
    public const string RestartedMidStart = "Deskbar restarted on the server during the start.";

    // After a restart of Deskbar on this PC: a start that was in flight died with it, so it is refused at once instead of
    // waiting out StartLimit; the client's re-send starts it again.
    public HostedBook Restarted(DateTimeOffset now) =>
        new(Sessions.Select(s => s.State == HostedState.Starting
            ? s with { State = HostedState.Refused, Problem = RestartedMidStart, Since = now }
            : s).ToValueList());

    // What the client is sent after every poll.
    public HostedRows Rows() =>
        new(Sessions.Select(s => new HostedRow(s.TaskId, s.State, s.ShortId, s.SessionId, s.Busy, s.Problem, s.Since)).ToValueList());
}
