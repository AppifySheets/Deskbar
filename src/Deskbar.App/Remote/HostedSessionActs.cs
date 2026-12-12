using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;
using Deskbar.Hosting;

namespace Deskbar.App.Remote;

// THE SERVER CARRIES OUT THE CLIENT'S ACTS ON A HOSTED SESSION (remote sessions step 5, part A; RemoteHosting.Act hands
// them here, already checked against its book).
//
// A hosted session has no task on this PC, like the manager's session, so a comment takes the road the manager's wakes take
// (ManagerActions.ToRunning): CommentWake.PlanFor over the one session, against a fresh `claude agents` list and this PC's
// own comment inbox, which is where the session's Stop-hook waiter looks.
//   * Inbox: the waiter is alive; the message goes into the inbox and the waiter hands it over within seconds (or the
//     running turn's next Stop does).
//   * Resume: the session does not run; it is resumed with the message as its prompt (`claude --bg --resume <id> <text>`),
//     its old waiter retired first so an orphan cannot claim the next message (task daeaa26c).
//   * StopThenResume: listed, but its waiter lapsed; stopped, then resumed with the message.
// Stop is the Stop button's Esc (ClaudeSessions.StopTurn): `claude stop`, then a bare resume, so the session stays with its
// conversation, idle. End is End's (ClaudeSessions.EndSession): `claude stop` and every Claude process of the session
// killed; the client marks its task's entry ended by the user, so nothing on either PC brings it back on its own (the
// keeper here never adopts a hosted session anyway, RemoteHosting.IsHosted).
//
// What is not here yet, and is part B's: the usage pace, the machine-busy hold and keep-warm for hosted sessions. A comment
// goes at once, as the user's own comment does on the client.
//
// Threads: every call comes from the pool (RemoteHosting.Act) and runs on the UI thread (`ui`), where ClaudeSessions lives.
public sealed class HostedSessionActs(ClaudeSessions sessions, CommentInbox inbox, Func<Func<Task<Result<string>>>, Task<Result<string>>> ui,
    Func<string, Maybe<int>, int> endProcesses, Action<string> trace)
{
    // A SESSION THIS SERVER WOKE MOMENTS AGO TAKES THE NEXT MESSAGE IN ITS INBOX (as CommentWaker's `handed` does on the
    // client, review item 1 of task 3c321bab). Right after a resume the list can still show the session idle, and its old
    // waiter was retired, so it looks lapsed: a second comment would plan a stop and resume and kill the turn the first one
    // started. For Settle after this server resumed or handed a message to a session, a comment goes into its inbox, which
    // the turn's Stop hook reads. UI thread only.
    static readonly TimeSpan Settle = TimeSpan.FromSeconds(60);
    ImmutableDictionary<string, DateTimeOffset> touched = ImmutableDictionary<string, DateTimeOffset>.Empty;

    bool TouchedLately(string sessionId) => touched.TryGetValue(sessionId, out var at) && DateTimeOffset.UtcNow - at < Settle;

    void Touch(string sessionId) =>
        touched = touched.Where(pair => DateTimeOffset.UtcNow - pair.Value < Settle).ToImmutableDictionary().SetItem(sessionId, DateTimeOffset.UtcNow);

    public Task<Result<string>> Carry(HostedActRequest request) =>
        ui(() => request.Kind switch
        {
            HostedActKind.Comment => Comment(request),
            HostedActKind.Stop => Stop(request),
            HostedActKind.End => End(request),
            var other => Task.FromResult(Result.Failure<string>($"unknown act {other}")),
        });

    async Task<Result<string>> Comment(HostedActRequest request)
    {
        var listed = await Listed();
        var session = new TaskSession(request.SessionId, request.Folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None);
        var settling = TouchedLately(request.SessionId);
        var plan = settling
            ? new WakePlan.Inbox(request.SessionId)
            : CommentWake.PlanFor([session], listed.ToList(), sessions.TranscriptExists, inbox.Lapsed);
        // Marked before any await, so a comment that arrives while this one's resume is under way sees it.
        if (plan is WakePlan.Inbox or WakePlan.Resume or WakePlan.StopThenResume) Touch(request.SessionId);
        trace($"hosted acts: comment for {request.SessionId} goes by {plan.GetType().Name}");
        return plan switch
        {
            // Not running yet listed as needing the inbox: its orphaned waiter is retired first, so the message waits for
            // the next turn instead of being claimed by nobody (as ManagerActions.ByRoad does).
            WakePlan.Inbox(var id) => Result.Success()
                .Tap(() => { if (!Runs(listed, id) && !settling) inbox.Retire(id); })
                .Bind(() => inbox.Deliver(id, request.Text))
                .Map(() => HostedActRoad.Inbox),
            WakePlan.Resume => await ResumedWith(request, HostedActRoad.Resumed),
            WakePlan.StopThenResume(_, var shortId) => await StopFirst(shortId) is { IsFailure: true } notStopped
                ? Result.Failure<string>($"the session could not be stopped to take the comment: {notStopped.Error}")
                : await ResumedWith(request, HostedActRoad.StoppedAndResumed),
            WakePlan.Nothing(var why) => Result.Failure<string>(why),
            var road => Result.Failure<string>($"no road for {road.GetType().Name}"),
        };
    }

    // Esc: the turn stopped, the session brought back idle with its conversation (no prompt, so no turn and no model call).
    async Task<Result<string>> Stop(HostedActRequest request)
    {
        var listed = await Listed();
        if (!Runs(listed, request.SessionId)) return Result.Failure<string>("Claude is not running on the other PC for this task.");
        var stopped = await StopFirst(ShortIdOf(request, listed));
        if (stopped.IsFailure) return Result.Failure<string>($"Claude's turn could not be stopped: {stopped.Error}");
        inbox.Retire(request.SessionId);
        var back = await sessions.RunAndFind(["--bg", "--resume", request.SessionId], request.Folder, request.SessionId);
        return back.IsSuccess
            ? Result.Success(HostedActRoad.Stopped)
            : Result.Failure<string>($"Claude's turn was stopped, but the session could not be resumed: {back.Error}");
    }

    // End: stopped and killed. A session already gone is ended all the same, as End does for a row with no process.
    async Task<Result<string>> End(HostedActRequest request)
    {
        var listed = await Listed();
        var row = listed.TryFirst(agent => agent.SessionId == request.SessionId);
        var stopped = row.Map(agent => agent.Background).GetValueOrDefault(true)
            ? await sessions.StopNow(ShortIdOf(request, listed))
            : Result.Success();
        var killed = await Task.Run(() => endProcesses(request.SessionId, row.Bind(agent => agent.Pid)));
        inbox.Retire(request.SessionId);
        var hadProcess = row.Map(agent => agent.HasProcess).GetValueOrDefault(false);
        trace($"hosted acts: ended {request.SessionId} (stop {(stopped.IsSuccess ? "ok" : stopped.Error)}, {killed} process tree(s) killed)");
        return hadProcess && killed == 0 && stopped.IsFailure
            ? Result.Failure<string>($"the session could not be ended: {stopped.Error}")
            : Result.Success(HostedActRoad.Ended);
    }

    // The resume that carries the message, its old waiter retired first (see the header).
    async Task<Result<string>> ResumedWith(HostedActRequest request, string road)
    {
        inbox.Retire(request.SessionId);
        var resumed = await sessions.RunAndFind(ClaudeSessions.MessageArguments(request.SessionId, request.Text, chrome: false), request.Folder, request.SessionId);
        return resumed.IsSuccess ? Result.Success(road) : Result.Failure<string>($"the session could not be resumed: {resumed.Error}");
    }

    // StopForResume, not StopNow: it returns only once a resume no longer forks a copy (task 07603ada).
    Task<Result> StopFirst(string shortId) => sessions.StopForResume(shortId);

    // A fresh list, or the last poll's when it cannot be read: the road is judged on what runs now.
    async Task<IReadOnlyCollection<ClaudeAgent>> Listed()
    {
        var fresh = await sessions.ListNow();
        return fresh.IsSuccess ? fresh.Value.ToList() : sessions.LiveAgents;
    }

    static bool Runs(IReadOnlyCollection<ClaudeAgent> listed, string sessionId) =>
        listed.Any(agent => agent.SessionId == sessionId && agent.HasProcess);

    // The list's short id first (a resume can print a new one), then the record's, then the id's first eight characters,
    // which is what `claude --bg` prints.
    static string ShortIdOf(HostedActRequest request, IReadOnlyCollection<ClaudeAgent> listed) =>
        listed.TryFirst(agent => agent.SessionId == request.SessionId).Bind(agent => agent.ShortId)
            .Or(request.ShortId)
            .GetValueOrDefault(request.SessionId[..Math.Min(8, request.SessionId.Length)]);
}
