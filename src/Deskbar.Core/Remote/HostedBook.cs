using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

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

    // Ended and refused records are kept this long for the client to see, then dropped, unless still listed.
    public static readonly TimeSpan KeepEnded = TimeSpan.FromDays(1);

    public Maybe<HostedSession> Of(Guid taskId) => Sessions.FirstOrDefault(s => s.TaskId == taskId).AsMaybe();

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

    // A poll of `claude agents`. A record whose session is listed with a process is running (again, if it had ended) and
    // learns its session id and busy state; listed without one, its process is gone and it has ended; missing for ListLag
    // past its last listing (or its start), it has ended. A start stuck past StartLimit is refused. Finished records go
    // after KeepEnded unless their session is still listed.
    public HostedBook Seen(IReadOnlyCollection<ListedSession> listed, DateTimeOffset now)
    {
        ListedSession? RowOf(HostedSession s) =>
            listed.FirstOrDefault(l => (s.ShortId is not null && l.ShortId == s.ShortId) || (s.SessionId is not null && l.SessionId == s.SessionId));

        HostedSession Next(HostedSession s) => (s.State, RowOf(s)) switch
        {
            (HostedState.Running or HostedState.Ended, { HasProcess: true } row) =>
                s with { State = HostedState.Running, SessionId = row.SessionId, Busy = row.Busy, LastListed = now,
                    Since = s.State == HostedState.Running ? s.Since : now },
            (HostedState.Running, { } row) =>
                s with { State = HostedState.Ended, SessionId = row.SessionId, Busy = false, Since = now },
            (HostedState.Running, null) when now - (s.LastListed ?? s.Since) > ListLag =>
                s with { State = HostedState.Ended, Busy = false, Since = now },
            (HostedState.Starting, _) when now - s.Since > StartLimit =>
                s with { State = HostedState.Refused, Problem = "The start did not finish on the server.", Since = now },
            _ => s,
        };

        return new(Sessions
            .Select(Next)
            .Where(s => s.State is HostedState.Starting or HostedState.Running || RowOf(s) is not null || now - s.Since <= KeepEnded)
            .ToValueList());
    }

    // After a restart of Deskbar on this PC: a start that was in flight died with it, so it is refused at once instead of
    // waiting out StartLimit; the client's re-send starts it again.
    public HostedBook Restarted(DateTimeOffset now) =>
        new(Sessions.Select(s => s.State == HostedState.Starting
            ? s with { State = HostedState.Refused, Problem = "Deskbar restarted on the server during the start.", Since = now }
            : s).ToValueList());

    // What the client is sent after every poll.
    public HostedRows Rows() =>
        new(Sessions.Select(s => new HostedRow(s.TaskId, s.State, s.ShortId, s.SessionId, s.Busy, s.Problem, s.Since)).ToValueList());
}
