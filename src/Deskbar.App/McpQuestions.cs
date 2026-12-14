using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Deskbar.Hosting;

namespace Deskbar.App;

// THE MCP SERVERS' QUESTION ON THE TASK, ASKED AND ANSWERED (Deskbar task e0324eb0; the question's words and buttons are
// McpQuestion, where the answer is saved and why is McpApproval).
//
// ASKED from three places, each where Deskbar already learns that a session waits on a question at its start:
//   * a start on this PC whose session is listed with no process and no transcript (ClaudeSessions.Find, StartWaits);
//   * a comment or a message of Deskbar's that finds the task's session waiting (CommentWaker's WaitsAtStart);
//   * a paired server's row that carries HostedBook.WaitingProblem (HostedStarts.WaitingLine), only for a server that
//     carries out the answer (LinkFeatures.AnswerStart); an older server's session is left to its terminal as before.
// It is asked only when the task waits on no other question (a session's `task ask` or a pull request hand-over must not
// be replaced), and, for a session here, only when the folder's .mcp.json has a server that no settings file decides: a
// session that waits on the folder's trust instead is left to the terminal, with WaitingAtStart's lines. A server's row does
// not say which question its session waits on, so there the MCP question is asked for any; if it was the trust question,
// the server answers that no MCP server waits, and the thread says so.
//
// WHERE IT WAS ASKED is remembered per task (`asked`, in memory): for a hosted session, the session, its server and the
// machine's name. The click then goes where the question came from, and a hosted row that runs, ends or is gone settles
// only the question asked for that very session (NoLongerWaits), never one asked for another session of the task. After a
// restart of Deskbar nothing is remembered, so a click falls back to the task's newest live hosted session, else this PC.
//
// ANSWERED by the click (TasksBoard's deskbarAnswer, before it would become a comment):
//   * for a session here, a fresh `claude agents` list finds the task's waiting session (WaitingAtStart.Of), the answer is
//     saved in its folder (McpApprovalFile.Answer) and the session respawned (ClaudeSessions.Respawn); the question is
//     settled once that worked. When nothing waits any more it is settled with NoLongerWaits; any other failure is said in
//     the thread and the question stays, so another click can try again;
//   * for a session on a paired server, the answer crosses the link (HostedActSender.AnswerStart) and the question is
//     settled at once with SentTo; the server's reply follows in the thread, and a refusal lets the question be asked again
//     (Carried).
// For AskAgainAfter after a click, the question is not asked again for that task: the respawned session takes a moment to
// show a process, and until then every road above still sees it waiting.
//
// SERVER BY SERVER (Deskbar task 8495fd3e). The servers the question is about are remembered with where it was asked
// (`asked`): read from the folder for a session here, sent on the server's waiting row for a hosted one (HostedRow.McpPending,
// renewed on every row so a server decided meanwhile in a terminal drops off). ServersOf gives them to the task's page,
// which docks a checkbox card under the question (TasksWindow.McpCard), and Pick carries out its "Start with the ticked"
// exactly as a button is carried out, only with McpAnswer.Only. A hosted session gets the card only from a server that
// takes a pick (HostedActSender.AnswersPick). After a restart of Deskbar a hosted row brings the names back with its next
// poll; for a session here the card comes back only when the question is asked again, and the buttons work meanwhile.
//
// UI thread only, like TaskService's other callers here.
public sealed class McpQuestions(TaskService tasks, ClaudeSessions sessions, Func<Remote.HostedActSender?> hosted,
    Func<Guid, Maybe<string>> machineOf, Action<string> trace)
{
    /// <summary>How long after a click the question is not asked again on the same task (see the header).</summary>
    public static readonly TimeSpan AskAgainAfter = TimeSpan.FromMinutes(3);

    // Where a task's question was asked: a hosted session (its id, server and machine name), or none for this PC; and the
    // servers it is about, for the checkbox card (none: the card is not drawn).
    sealed record Asked(Maybe<(string SessionId, Guid Server, string Machine)> Remote, IReadOnlyList<string> Servers);

    ImmutableDictionary<Guid, Asked> asked = ImmutableDictionary<Guid, Asked>.Empty;

    // When each task's question was last answered by a click.
    ImmutableDictionary<Guid, DateTimeOffset> answered = ImmutableDictionary<Guid, DateTimeOffset>.Empty;

    // Tasks whose answer here is being carried out now, so a second click does not run it twice.
    ImmutableHashSet<Guid> carrying = ImmutableHashSet<Guid>.Empty;

    // The task, open, waiting on no question, and not answered by a click lately.
    Maybe<TaskItem> Askable(Guid taskId) =>
        tasks.Board.Tasks.TryFirst(t => t.Id == taskId)
            .Where(task => task.IsOpen && task.Question.HasNoValue
                && !(answered.TryGetValue(taskId, out var at) && tasks.Now - at < AskAgainAfter));

    /// <summary>A session of the task on this PC waits at its start in <paramref name="folder"/>: asked when MCP servers wait there.</summary>
    public void AskHere(Guid taskId, string folder)
    {
        if (Askable(taskId) is not { HasValue: true }) return;
        var servers = Pending(folder);
        if (servers.Count == 0)
        {
            trace($"mcp question: {taskId} waits at its start in {folder}, but no MCP server waits for an answer there; not asked");
            return;
        }
        // Remembered BEFORE the ask (review of task 8495fd3e): Ask redraws the page synchronously, and the card reads the
        // servers from here then, so set after it the card would wait for the next unrelated redraw.
        asked = asked.SetItem(taskId, new Asked(Maybe<(string, Guid, string)>.None, servers));
        tasks.Ask(taskId, McpQuestion.Text(folder, servers), TaskComment.DeskbarAuthor, McpQuestion.Options)
            .TapError(_ => asked = asked.Remove(taskId))
            .Tap(() => trace($"mcp question: {taskId} asks about {string.Join(", ", servers)} in {folder}"))
            .TapError(e => trace($"mcp question: {taskId} not asked: {e}"));
    }

    /// <summary>
    /// Session <paramref name="sessionId"/> of the task on <paramref name="server"/> (<paramref name="machine"/>) waits at
    /// its start (HostedBook.WaitingProblem): asked, when that server carries out the answer. <paramref name="servers"/>:
    /// the MCP servers its row says wait there (HostedRow.McpPending; none from an older server), kept for the card and
    /// renewed on every row while the question asked for this session shows.
    /// </summary>
    public void AskOn(Guid taskId, string sessionId, Guid server, string machine, IReadOnlyList<string> servers)
    {
        if (hosted()?.AnswersStart(server) != true) return;
        var remote = Maybe.From((sessionId, server, machine));
        // Already asked (by this run of Deskbar for this session, or before a restart, when nothing is remembered): only
        // the names are renewed, so the card follows what still waits there.
        if (tasks.Board.Tasks.TryFirst(t => t.Id == taskId) is { HasValue: true } shown && McpQuestion.Asks(shown.Value))
        {
            if (!asked.TryGetValue(taskId, out var was) || was.Remote.Map(r => r.SessionId == sessionId).GetValueOrDefault(false))
                asked = asked.SetItem(taskId, new Asked(remote, servers));
            return;
        }
        if (Askable(taskId) is not { HasValue: true }) return;
        // Remembered before the ask, for the same reason as in AskHere.
        asked = asked.SetItem(taskId, new Asked(remote, servers));
        tasks.Ask(taskId, McpQuestion.HostedText(machine), TaskComment.DeskbarAuthor, McpQuestion.Options)
            .TapError(_ => asked = asked.Remove(taskId))
            .Tap(() => trace($"mcp question: {taskId} asks about the MCP servers of session {sessionId} on {machine}"))
            .TapError(e => trace($"mcp question: {taskId} not asked: {e}"));
    }

    /// <summary>
    /// Session <paramref name="sessionId"/> of the task on a server does not wait at its start any more (it runs, ended, or
    /// is gone): the question asked for that session, if it still shows, is settled with NoLongerWaits.
    /// </summary>
    public void NoLongerWaits(Guid taskId, string sessionId)
    {
        if (!asked.TryGetValue(taskId, out var where) || !where.Remote.Map(r => r.SessionId == sessionId).GetValueOrDefault(false)) return;
        asked = asked.Remove(taskId);
        if (tasks.Board.Tasks.TryFirst(t => t.Id == taskId) is { HasValue: true } found && McpQuestion.Asks(found.Value))
            tasks.SettleQuestion(new Settlement(taskId, found.Value.Question.Value, McpQuestion.NoLongerWaits, []));
    }

    /// <summary>The server answered the act for the task (HostedActSender.StartAnswered): a refusal lets the question come back.</summary>
    public void Carried(Guid taskId, bool worked)
    {
        if (!worked) answered = answered.Remove(taskId);
    }

    /// <summary>
    /// A click on an answer button: a value when it is one of this question's two buttons (Deskbar acts on it), none for any
    /// other question or words, which go on as the person's comment.
    /// </summary>
    public Maybe<Result> Answer(Guid taskId, string option) =>
        tasks.Board.Tasks.TryFirst(t => t.Id == taskId)
            .Bind(task => McpQuestion.Chosen(task, option).Map(answer => Carry(task, answer)));

    /// <summary>
    /// The servers the task's checkbox card offers (Deskbar task 8495fd3e): the ones the question is about, while the task
    /// shows it and the answer can be a pick there (a hosted session's server takes one). None: no card.
    /// </summary>
    public IReadOnlyList<string> ServersOf(Guid taskId) =>
        // Not while an answer here is being carried out (a respawn takes seconds): a second click would be swallowed by
        // `carrying`, so the card steps aside until the question is settled or the failure is noted, which redraws.
        !carrying.Contains(taskId)
        && asked.TryGetValue(taskId, out var where) && where.Servers.Count > 0
        && tasks.Board.Tasks.TryFirst(t => t.Id == taskId) is { HasValue: true } task && McpQuestion.Asks(task.Value)
        && where.Remote.Map(r => hosted()?.AnswersPick(r.Server) == true).GetValueOrDefault(true)
            ? where.Servers
            : [];

    /// <summary>
    /// The card's "Start with the ticked": <paramref name="ticked"/> approved, every other server that waits refused
    /// (McpAnswer.Only), carried out as a button's answer is. A failure when the task no longer asks the question.
    /// </summary>
    public Result Pick(Guid taskId, IReadOnlyList<string> ticked) =>
        tasks.Board.Tasks.TryFirst(t => t.Id == taskId) is { HasValue: true } task && McpQuestion.Asks(task.Value)
            ? Carry(task.Value, McpAnswer.Only(ticked))
            : Result.Failure(McpQuestion.NoLongerWaits);

    Result Carry(TaskItem task, McpAnswer answer)
    {
        // Where it was asked, or after a restart the task's newest live hosted session (none: this PC).
        var remote = asked.TryGetValue(task.Id, out var where)
            ? where.Remote
            : task.Sessions.Where(s => s.Hosted && s.IsLive).MaxBy(s => s.Joined) is { } newest
                ? Maybe.From((newest.Id, newest.Host.Value, machineOf(newest.Host.Value).GetValueOrDefault("the server")))
                : Maybe<(string SessionId, Guid Server, string Machine)>.None;
        return remote.HasValue ? ToServer(task, answer, remote.Value) : HereStarted(task, answer);
    }

    Result ToServer(TaskItem task, McpAnswer answer, (string SessionId, Guid Server, string Machine) remote)
    {
        if (task.Sessions.FirstOrDefault(s => s.Id == remote.SessionId && s.IsLive) is not { } session)
        {
            Settle(task.Id, McpQuestion.NoLongerWaits);
            return Result.Success();
        }
        if (hosted() is not { } sender) return Result.Failure($"{remote.Machine} cannot be reached from here yet.");
        return sender.AnswerStart(task.Id, session, answer)
            .Tap(() => answered = answered.SetItem(task.Id, tasks.Now))
            .Tap(() => Settle(task.Id, McpQuestion.SentTo(answer, remote.Machine)))
            .Tap(() => trace($"mcp question: {task.Id}'s answer ({McpQuestion.Words(answer)}) goes to {remote.Machine} for {session.Id}"));
    }

    // The answer for a session on this PC, carried out in the background (a list read, a file, a respawn); the click itself
    // only starts it.
    Result HereStarted(TaskItem task, McpAnswer answer)
    {
        if (carrying.Contains(task.Id)) return Result.Success();
        carrying = carrying.Add(task.Id);
        answered = answered.SetItem(task.Id, tasks.Now);
        _ = Here(task.Id, answer);
        return Result.Success();
    }

    async Task Here(Guid taskId, McpAnswer answer)
    {
        try
        {
            var done = await Respawned(taskId, answer);
            if (done.IsSuccess) Settle(taskId, McpQuestion.Settled(answer));
            else if (done.Error == McpQuestion.NoLongerWaits) Settle(taskId, McpQuestion.NoLongerWaits);
            else
            {
                // The question stays for another click, which may be asked again at once.
                answered = answered.Remove(taskId);
                trace($"mcp question: {taskId}'s answer not carried out: {done.Error}");
                tasks.Note(taskId, $"Your answer about the project's MCP servers was not carried out: {done.Error}");
            }
        }
        finally
        {
            carrying = carrying.Remove(taskId);
        }
    }

    // The question settled with Deskbar's line, if the task still shows it.
    void Settle(Guid taskId, string line)
    {
        asked = asked.Remove(taskId);
        if (tasks.Board.Tasks.TryFirst(t => t.Id == taskId) is { HasValue: true } found && McpQuestion.Asks(found.Value))
            tasks.SettleQuestion(new Settlement(taskId, found.Value.Question.Value, line, []));
    }

    async Task<Result> Respawned(Guid taskId, McpAnswer answer)
    {
        var listed = await sessions.ListNow();
        if (listed.IsFailure) return Result.Failure($"Claude's sessions could not be read ({listed.Error}).");
        if (tasks.Board.Tasks.TryFirst(t => t.Id == taskId) is not { HasValue: true } task) return Result.Failure(McpQuestion.NoLongerWaits);
        if (WaitingAtStart.Of(task.Value, listed.Value.ToList(), sessions.Unbegun, tasks.Now) is not { HasValue: true } waiting)
            return Result.Failure(McpQuestion.NoLongerWaits);
        var folder = waiting.Value.Folder;
        var saved = await Task.Run(() => McpApprovalFile.Answer(folder, answer));
        if (saved.IsFailure) return Result.Failure(saved.Error);
        // WaitingAtStart.Of only gives a session whose id is listed, so this row is there.
        var row = listed.Value.First(agent => agent.SessionId == waiting.Value.Id);
        var shortId = row.ShortId.GetValueOrDefault(row.SessionId[..Math.Min(8, row.SessionId.Length)]);
        trace($"mcp question: {string.Join(", ", saved.Value)} answered ({McpQuestion.Words(answer)}) in {folder}, respawning {shortId}");
        return (await sessions.Respawn(shortId)).MapError(e => $"the answer was saved, but the session did not start again: {e}");
    }

    // The servers waiting for an answer in the folder; none when the files cannot be read.
    IReadOnlyList<string> Pending(string folder)
    {
        try
        {
            return McpApprovalFile.Pending(folder);
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            trace($"mcp question: {folder}'s MCP files not read: {e.Message}");
            return [];
        }
    }
}
