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
// be replaced), and, for a session here, only when the folder's .mcp.json has a server that no settings file decides. An
// older server's row does not say which question its session waits on, so there the MCP question is asked for any; if it
// was the trust question, the server answers that no MCP server waits, and the thread says so.
//
// THE FOLDER TRUST QUESTION (Deskbar task 9b507251, TrustQuestion) is asked from the same three places, and FIRST: Claude
// Code asks for the folder's trust before it asks about the MCP servers. For a session here, when Claude Code's .claude.json
// trusts neither the folder nor a folder above it (ClaudeTrustFile.Trusts; a file that cannot be read says nothing, and the
// MCP question is asked as before); for a hosted one, when its server's row says so (HostedRow.TrustPending) and the server
// carries out the yes (LinkFeatures.AnswerTrust). Its "Yes, I trust this folder" marks the folder trusted (ClaudeTrustFile.
// Accept, here or on the server) and respawns the session, as the MCP answer does; its "No, exit" ends the session
// (ClaudeSessions.EndSession, which also ends a hosted one over the link), as the terminal's choice exits Claude. Once the
// folder is trusted, a session that then waits on the MCP servers gets that question: AskAgainAfter holds back only the
// question that was answered, never the other one.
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
    // servers it is about, for the checkbox card (none: the card is not drawn, and none for the trust question).
    sealed record Asked(Maybe<(string SessionId, Guid Server, string Machine)> Remote, IReadOnlyList<string> Servers);

    // Which of the two questions: the MCP servers' (false) or the folder's trust (true). Keys `answered`, so a click on one
    // holds back only that one (see the header).
    readonly record struct Answered(Guid TaskId, bool Trust);

    ImmutableDictionary<Guid, Asked> asked = ImmutableDictionary<Guid, Asked>.Empty;

    // When each task's question, of each kind, was last answered by a click.
    ImmutableDictionary<Answered, DateTimeOffset> answered = ImmutableDictionary<Answered, DateTimeOffset>.Empty;

    // Tasks whose answer here is being carried out now, so a second click does not run it twice.
    ImmutableHashSet<Guid> carrying = ImmutableHashSet<Guid>.Empty;

    // The task, open, waiting on no question, and this kind of question not answered by a click lately.
    Maybe<TaskItem> Askable(Guid taskId, bool trust) =>
        tasks.Board.Tasks.TryFirst(t => t.Id == taskId)
            .Where(task => task.IsOpen && task.Question.HasNoValue
                && !(answered.TryGetValue(new Answered(taskId, trust), out var at) && tasks.Now - at < AskAgainAfter));

    // Whether the task shows either of the two questions now.
    static bool AsksEither(TaskItem task) => McpQuestion.Asks(task) || TrustQuestion.Asks(task);

    /// <summary>
    /// A session of the task on this PC waits at its start in <paramref name="folder"/>: the folder trust question when
    /// Claude Code does not trust the folder, else the MCP question when MCP servers wait there.
    /// </summary>
    public void AskHere(Guid taskId, string folder)
    {
        if (Untrusted(folder))
        {
            if (Askable(taskId, trust: true) is not { HasValue: true }) return;
            asked = asked.SetItem(taskId, new Asked(Maybe<(string, Guid, string)>.None, []));
            tasks.Ask(taskId, TrustQuestion.Text(folder), TaskComment.DeskbarAuthor, TrustQuestion.Options)
                .TapError(_ => asked = asked.Remove(taskId))
                .Tap(() => trace($"trust question: {taskId} asks whether to trust {folder}"))
                .TapError(e => trace($"trust question: {taskId} not asked: {e}"));
            return;
        }
        if (Askable(taskId, trust: false) is not { HasValue: true }) return;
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
    public void AskOn(Guid taskId, string sessionId, Guid server, string machine, IReadOnlyList<string> servers, bool untrusted)
    {
        if (hosted()?.AnswersStart(server) != true) return;
        var remote = Maybe.From((sessionId, server, machine));
        // The folder trust question first (Deskbar task 9b507251), from a server that carries out its yes; an older server's
        // untrusted session gets the MCP question, as before.
        var trust = untrusted && hosted()?.AnswersTrust(server) == true;
        // Already asked (by this run of Deskbar for this session, or before a restart, when nothing is remembered): only
        // the names are renewed, so the card follows what still waits there.
        if (tasks.Board.Tasks.TryFirst(t => t.Id == taskId) is { HasValue: true } shown && AsksEither(shown.Value))
        {
            if (!asked.TryGetValue(taskId, out var was) || was.Remote.Map(r => r.SessionId == sessionId).GetValueOrDefault(false))
                asked = asked.SetItem(taskId, new Asked(remote, TrustQuestion.Asks(shown.Value) ? [] : servers));
            return;
        }
        if (Askable(taskId, trust) is not { HasValue: true }) return;
        // Remembered before the ask, for the same reason as in AskHere.
        asked = asked.SetItem(taskId, new Asked(remote, trust ? [] : servers));
        if (trust)
        {
            tasks.Ask(taskId, TrustQuestion.HostedText(machine), TaskComment.DeskbarAuthor, TrustQuestion.Options)
                .TapError(_ => asked = asked.Remove(taskId))
                .Tap(() => trace($"trust question: {taskId} asks whether to trust the folder of session {sessionId} on {machine}"))
                .TapError(e => trace($"trust question: {taskId} not asked: {e}"));
            return;
        }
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
        if (tasks.Board.Tasks.TryFirst(t => t.Id == taskId) is { HasValue: true } found && AsksEither(found.Value))
            tasks.SettleQuestion(new Settlement(taskId, found.Value.Question.Value, McpQuestion.NoLongerWaits, []));
    }

    /// <summary>The server answered the act for the task (HostedActSender.StartAnswered): a refusal lets the question come back.</summary>
    public void Carried(Guid taskId, bool worked)
    {
        if (!worked) answered = answered.Remove(new Answered(taskId, false)).Remove(new Answered(taskId, true));
    }

    /// <summary>
    /// A click on an answer button: a value when it is one of the two buttons of the MCP question or of the folder trust
    /// question (Deskbar acts on it), none for any other question or words, which go on as the person's comment.
    /// </summary>
    public Maybe<Result> Answer(Guid taskId, string option) =>
        tasks.Board.Tasks.TryFirst(t => t.Id == taskId)
            .Bind(task => McpQuestion.Chosen(task, option).Map(answer => Carry(task, answer))
                .Or(() => TrustQuestion.Chosen(task, option).Map(trust => CarryTrust(task, trust))));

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

    // Where the task's question was asked, or after a restart the task's newest live hosted session (none: this PC).
    Maybe<(string SessionId, Guid Server, string Machine)> RemoteOf(TaskItem task) =>
        asked.TryGetValue(task.Id, out var where)
            ? where.Remote
            : task.Sessions.Where(s => s.Hosted && s.IsLive).MaxBy(s => s.Joined) is { } newest
                ? Maybe.From((newest.Id, newest.Host.Value, machineOf(newest.Host.Value).GetValueOrDefault("the server")))
                : Maybe<(string SessionId, Guid Server, string Machine)>.None;

    Result Carry(TaskItem task, McpAnswer answer) =>
        RemoteOf(task) is { HasValue: true } remote
            ? ToServer(task, answer, remote.Value)
            : HereStarted(task, trust: false, () => Respawned(task.Id, answer), McpQuestion.Settled(answer),
                failed: "Your answer about the project's MCP servers was not carried out");

    // The folder trust question's click (Deskbar task 9b507251): a yes trusts the folder and respawns the session, here or
    // on its server; a "No, exit" ends the session, as the terminal's choice exits Claude.
    Result CarryTrust(TaskItem task, bool trust) =>
        RemoteOf(task) is { HasValue: true } remote
            ? TrustToServer(task, trust, remote.Value)
            : HereStarted(task, trust: true, () => trust ? TrustedHere(task.Id) : ExitedHere(task.Id),
                trust ? TrustQuestion.Trusted : TrustQuestion.Exited,
                failed: "Your answer about trusting the folder was not carried out");

    Result TrustToServer(TaskItem task, bool trust, (string SessionId, Guid Server, string Machine) remote)
    {
        if (task.Sessions.FirstOrDefault(s => s.Id == remote.SessionId && s.IsLive) is not { } session)
        {
            Settle(task.Id, McpQuestion.NoLongerWaits);
            return Result.Success();
        }
        // "No, exit": End, which crosses the link and marks the session ended by the user once the server has ended it
        // (ClaudeSessions.EndSession says so in the thread itself).
        if (!trust)
        {
            answered = answered.SetItem(new Answered(task.Id, true), tasks.Now);
            Settle(task.Id, TrustQuestion.Exited);
            _ = sessions.EndSession(task.Id, session);
            trace($"trust question: {task.Id}'s No, exit ends {session.Id} on {remote.Machine}");
            return Result.Success();
        }
        if (hosted() is not { } sender) return Result.Failure($"{remote.Machine} cannot be reached from here yet.");
        return sender.AnswerTrust(task.Id, session)
            .Tap(() => answered = answered.SetItem(new Answered(task.Id, true), tasks.Now))
            .Tap(() => Settle(task.Id, TrustQuestion.SentTo(remote.Machine)))
            .Tap(() => trace($"trust question: {task.Id}'s yes goes to {remote.Machine} for {session.Id}"));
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
            .Tap(() => answered = answered.SetItem(new Answered(task.Id, false), tasks.Now))
            .Tap(() => Settle(task.Id, McpQuestion.SentTo(answer, remote.Machine)))
            .Tap(() => trace($"mcp question: {task.Id}'s answer ({McpQuestion.Words(answer)}) goes to {remote.Machine} for {session.Id}"));
    }

    // The answer for a session on this PC, carried out in the background (a list read, a file, a respawn or an end); the
    // click itself only starts it. `work` does it; `settled` is Deskbar's line once it worked; `failed` opens the line when
    // it did not. `trust` says which question it answers (see `answered`).
    Result HereStarted(TaskItem task, bool trust, Func<Task<Result>> work, string settled, string failed)
    {
        if (carrying.Contains(task.Id)) return Result.Success();
        carrying = carrying.Add(task.Id);
        answered = answered.SetItem(new Answered(task.Id, trust), tasks.Now);
        _ = Here(task.Id, trust, work, settled, failed);
        return Result.Success();
    }

    async Task Here(Guid taskId, bool trust, Func<Task<Result>> work, string settled, string failed)
    {
        try
        {
            var done = await work();
            if (done.IsSuccess) Settle(taskId, settled);
            else if (done.Error == McpQuestion.NoLongerWaits) Settle(taskId, McpQuestion.NoLongerWaits);
            else
            {
                // The question stays for another click, which may be asked again at once.
                answered = answered.Remove(new Answered(taskId, trust));
                trace($"start question: {taskId}'s answer not carried out: {done.Error}");
                tasks.Note(taskId, $"{failed}: {done.Error}");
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
        if (tasks.Board.Tasks.TryFirst(t => t.Id == taskId) is { HasValue: true } found && AsksEither(found.Value))
            tasks.SettleQuestion(new Settlement(taskId, found.Value.Question.Value, line, []));
    }

    // The task's session here that waits at its start, from a fresh `claude agents` list (WaitingAtStart.Of), with that
    // list; a failure NoLongerWaits when none does.
    async Task<Result<(TaskSession Session, IReadOnlyList<ClaudeAgent> Listed)>> WaitingHere(Guid taskId)
    {
        var listed = await sessions.ListNow();
        if (listed.IsFailure) return Result.Failure<(TaskSession, IReadOnlyList<ClaudeAgent>)>($"Claude's sessions could not be read ({listed.Error}).");
        if (tasks.Board.Tasks.TryFirst(t => t.Id == taskId) is not { HasValue: true } task)
            return Result.Failure<(TaskSession, IReadOnlyList<ClaudeAgent>)>(McpQuestion.NoLongerWaits);
        var rows = listed.Value.ToList();
        return WaitingAtStart.Of(task.Value, rows, sessions.Unbegun, tasks.Now) is { HasValue: true } waiting
            ? Result.Success<(TaskSession, IReadOnlyList<ClaudeAgent>)>((waiting.Value, rows))
            : Result.Failure<(TaskSession, IReadOnlyList<ClaudeAgent>)>(McpQuestion.NoLongerWaits);
    }

    // `claude respawn` of the waiting session, by the short id its row gives (WaitingAtStart.Of only gives a listed one).
    async Task<Result> Respawn(TaskSession session, IReadOnlyList<ClaudeAgent> listed, string saved)
    {
        var row = listed.First(agent => agent.SessionId == session.Id);
        var shortId = row.ShortId.GetValueOrDefault(row.SessionId[..Math.Min(8, row.SessionId.Length)]);
        trace($"start question: {saved}, respawning {shortId}");
        return await sessions.Respawn(shortId);
    }

    // The trust question's yes here (Deskbar task 9b507251): the waiting session's folder trusted in Claude Code's
    // .claude.json (ClaudeTrustFile.Accept, which leaves the rest of the file alone), then the session respawned.
    async Task<Result> TrustedHere(Guid taskId)
    {
        var waiting = await WaitingHere(taskId);
        if (waiting.IsFailure) return Result.Failure(waiting.Error);
        var folder = waiting.Value.Session.Folder;
        var trusted = await Task.Run(() => ClaudeTrustFile.Accept(ClaudeTrustFile.DefaultPath, folder));
        if (trusted.IsFailure) return Result.Failure($"the folder could not be marked trusted ({trusted.Error}).");
        return (await Respawn(waiting.Value.Session, waiting.Value.Listed, $"{folder} trusted for Claude Code"))
            .MapError(e => $"the folder was trusted, but the session did not start again: {e}");
    }

    // The trust question's "No, exit" here: the waiting session ended, as End ends it (ClaudeSessions.EndSession, which says
    // so in the thread and marks it ended by the user, so nothing starts it again on its own).
    async Task<Result> ExitedHere(Guid taskId)
    {
        var waiting = await WaitingHere(taskId);
        if (waiting.IsFailure) return Result.Failure(waiting.Error);
        var ended = await sessions.EndSession(taskId, waiting.Value.Session);
        return ended.IsSuccess ? Result.Success() : Result.Failure(ended.Error);
    }

    async Task<Result> Respawned(Guid taskId, McpAnswer answer)
    {
        var waiting = await WaitingHere(taskId);
        if (waiting.IsFailure) return Result.Failure(waiting.Error);
        var folder = waiting.Value.Session.Folder;
        var saved = await Task.Run(() => McpApprovalFile.Answer(folder, answer));
        if (saved.IsFailure) return Result.Failure(saved.Error);
        return (await Respawn(waiting.Value.Session, waiting.Value.Listed,
                $"{string.Join(", ", saved.Value)} answered ({McpQuestion.Words(answer)}) in {folder}"))
            .MapError(e => $"the answer was saved, but the session did not start again: {e}");
    }

    // Whether Claude Code trusts neither the folder nor a folder above it (Deskbar task 9b507251). False when its
    // .claude.json cannot be read: nothing is known then, and the MCP question is asked as before.
    bool Untrusted(string folder) =>
        ClaudeTrustFile.Trusts(ClaudeTrustFile.DefaultPath, folder) is { HasValue: true, Value: false };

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
