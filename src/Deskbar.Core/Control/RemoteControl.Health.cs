using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Control;

// `task health [<id>]` (Deskbar-reports #37): why a task's Claude sessions cannot be reached. The rules are SessionHealth's;
// this prints them. It changes nothing, and the manager's `task:*` allow rule covers it.
//
// The answer waits for a fresh read of Claude Code's list and a look at the claude processes, a second or several on a
// slow machine, so it is a late reply (ControlReply.Later). A caller that cannot poll, a hosted session's call, gets the
// same answer from the last list Deskbar read, with `processesRead` false.
public sealed partial class RemoteControl
{
    ControlReply TaskHealth(TaskService service, TaskSessionCommands commands, Maybe<string> id) =>
        commands.Health is not { } health
            ? ControlReply.Fail("Claude sessions cannot be looked at in this copy of Deskbar")
            // An id that names no task, or several, is refused at once rather than after the look.
            : id.Match(name => service.Board.Find(name).Map(_ => true), () => Result.Success(true)).Match(
                _ => HealthReply(service, id, health.Polled()) with { Later = HealthAnswered(service, id, health.Fresh()) },
                ControlReply.Fail);

    // Awaited without ConfigureAwait(false) on purpose: it starts on the UI thread (Execute runs there), so the board and
    // the sessions' state are read there too.
    async Task<ControlReply> HealthAnswered(TaskService service, Maybe<string> id, Task<HealthFacts> facts) =>
        HealthReply(service, id, await facts);

    ControlReply HealthReply(TaskService service, Maybe<string> id, HealthFacts facts)
    {
        object Answer(IEnumerable<TaskItem> tasks) => new
        {
            listReadAt = facts.ReadAt,
            // Why the list below could not be read, or is older than was asked for; null when it is fresh.
            listProblem = facts.Listed.IsFailure ? facts.Listed.Error : facts.Stale.GetValueOrDefault(),
            processesRead = facts.Processes.HasValue,
            tasks = tasks.Select(task => HealthOf(task, facts, service.Now)).ToArray(),
        };
        return id.Match(
            name => service.Board.Find(name).Match(task => Success(Answer([task])), ControlReply.Fail),
            () => Success(Answer(service.Board.Tasks.Where(task => SessionHealth.NeedsALook(task, facts, service.Now)))));
    }

    object HealthOf(TaskItem task, HealthFacts facts, DateTimeOffset now) => new
    {
        id = task.Id,
        title = task.Title,
        status = StatusName(task.Status),
        statusLine = task.StatusLine,
        waitsToStart = WaitsToStart(task).GetValueOrDefault(),
        // As `task show`: the live sessions and the latest ended ones, so a repeating task's hundreds stay out.
        sessionsLeftOut = LeftOut(task, task.Sessions.Count - SessionsShown(task).Count, "ended session"),
        sessions = SessionsShown(task).Select(session => Health(session, facts, now)).ToArray(),
        // Starts Claude Code has not listed yet: the report's own case.
        startsNotListed = facts.Unlisted(task.Id).Select(start => SessionHealth.Of(start, facts, now) switch
        {
            var condition => new
            {
                shortId = start.ShortId,
                state = condition.State,
                why = condition.Why,
                pids = condition.Pids,
                jobRecord = JobRecord(facts.JobRecord(start.ShortId)),
                startedAt = start.At,
                folder = start.Folder,
            },
        }).ToArray(),
        startsRefused = facts.Refused(task.Id).Select(refused => new { machine = refused.Machine, at = refused.At, why = refused.Problem }).ToArray(),
        // The last thing the thread says went wrong with a start or a resume, whole; null when nothing did.
        lastStartProblem = SessionHealth.TroubleOf(task).Match(
            trouble => (object?)new { at = trouble.At, why = trouble.Text, sessionJoinedSince = trouble.JoinedSince },
            () => null),
    };

    static object Health(TaskSession session, HealthFacts facts, DateTimeOffset now)
    {
        var condition = SessionHealth.Of(session, facts, now);
        var listed = session.Hosted
            ? Maybe<ClaudeAgent>.None
            : facts.Listed.Match(list => list.TryFirst(agent => agent.SessionId == session.Id), _ => Maybe<ClaudeAgent>.None);
        return new
        {
            id = session.Id,
            state = condition.State,
            reachable = condition.Reachable,
            why = condition.Why,
            pids = condition.Pids,
            lastActivity = facts.LastActivity(session).Match(at => (DateTimeOffset?)at, () => null),
            machine = session.Hosted ? facts.Hosted(session).Map(server => server.Machine).GetValueOrDefault("another PC") : "this PC",
            // What Claude Code itself says: its list's row (null when it lists none) and its record of the background job.
            claudeLists = listed.Match(
                agent => (object?)new { state = agent.State.GetValueOrDefault(), busy = agent.Busy, waiting = agent.Waiting, hasProcess = agent.HasProcess, startedAt = agent.StartedAt.Match(at => (DateTimeOffset?)at, () => null) },
                () => null),
            jobRecord = session.Hosted
                ? JobRecord(facts.Hosted(session).Bind(server => server.Row).Bind(row => Maybe.From(row.Outcome!)))
                : JobRecord(facts.JobRecord(SessionHealth.ShortOf(session.Id))),
            joined = session.Joined,
            ended = session.Ended.Match(at => (DateTimeOffset?)at, () => null),
            folder = session.Folder,
        };
    }

    static object? JobRecord(Maybe<Remote.HostedOutcome> record) =>
        record.Match(job => (object?)new { state = job.State, detail = job.Detail, result = job.Result }, () => null);
}
