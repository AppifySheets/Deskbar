using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Remote;

// One session this PC runs for a task on the paired client (plan docs/superpowers/plans/2026-12-10-remote-sessions-step3.md,
// PR B). TaskId is the CLIENT's task id; this PC has no task for it. State is one of HostedState.
public sealed record HostedSession(
    Guid TaskId, string State, string? ShortId, string? SessionId, string Folder, string Title, string? Problem, DateTimeOffset Since)
{
    // Busy as of the last poll; not stored state worth keeping across a restart, but harmless in the file.
    public bool Busy { get; init; }
}

// The server's records of hosted sessions, saved as remote\hosted.json in the state folder. Pure: every change returns a
// new book, and the App saves it. The rules the review asked for (plan, R2 and R12) live here so they are tested:
// - a start is recorded before any work, so a repeat of the same StartHosted (the client re-sends until it sees a row)
//   finds it and changes nothing, and two starts of one task cannot run at once;
// - an ended or refused record is replaced by a new start;
// - every record goes into the rows, ended and refused included, so the client can tell "ended" from "not sent".
public sealed record HostedBook(ValueList<HostedSession> Sessions)
{
    public static readonly HostedBook Empty = new([]);

    // How long a session that was started may be missing from `claude agents` before it counts as ended: the list
    // can lag a fresh start by a few seconds (ClaudeSessions.Found polls up to 12 s for it).
    public static readonly TimeSpan ListLag = TimeSpan.FromMinutes(2);

    // A start that never got as far as a short id in this long (a clone of a big repo, then claude) is taken for failed,
    // so the client's re-send can start it again instead of waiting forever on a start that died with the process.
    public static readonly TimeSpan StartLimit = TimeSpan.FromMinutes(15);

    // Ended and refused records are kept this long for the client to see, then dropped.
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

    // Whether a session of this PC's `claude agents` list is one of ours, by full or short id. Never by folder: the person
    // may run their own sessions under the same root (plan, R4).
    // A session id that starts with a record's short id is that session too, as ClaudeSessions matches them: a hook carries
    // the full id from the session's first second, while the record learns it only at the next poll.
    public bool IsHosted(string? sessionId, string? shortId) =>
        Sessions.Any(s => s.State is HostedState.Starting or HostedState.Running
            && ((sessionId is not null && s.SessionId == sessionId)
                || (shortId is not null && s.ShortId == shortId)
                || (sessionId is not null && s.ShortId is { Length: > 0 } sid && sessionId.StartsWith(sid, StringComparison.OrdinalIgnoreCase))));

    // A poll of `claude agents`: a running record whose short id is listed learns its session id and busy state; one
    // that is missing past ListLag has ended; a start stuck past StartLimit is refused; old finished records go.
    public HostedBook Seen(IReadOnlyCollection<(string? ShortId, string SessionId, bool Busy)> listed, DateTimeOffset now) =>
        new(Sessions
            .Select(s => s.State switch
            {
                HostedState.Running when listed.FirstOrDefault(l => (s.ShortId is not null && l.ShortId == s.ShortId) || (s.SessionId is not null && l.SessionId == s.SessionId)) is { SessionId: not null } row
                    => s with { SessionId = row.SessionId, Busy = row.Busy },
                HostedState.Running when now - s.Since > ListLag
                    => s with { State = HostedState.Ended, Busy = false, Since = now },
                HostedState.Starting when now - s.Since > StartLimit
                    => s with { State = HostedState.Refused, Problem = "The start did not finish on the server.", Since = now },
                _ => s,
            })
            .Where(s => s.State is HostedState.Starting or HostedState.Running || now - s.Since <= KeepEnded)
            .ToValueList());

    // What the client is sent after every poll.
    public HostedRows Rows() =>
        new(Sessions.Select(s => new HostedRow(s.TaskId, s.State, s.ShortId, s.SessionId, s.Busy, s.Problem, s.Since)).ToValueList());
}
