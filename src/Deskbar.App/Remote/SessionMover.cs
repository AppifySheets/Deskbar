using System.Collections.Immutable;
using System.IO;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App.Remote;

// "RESTART ON" (server-first placement PR 3b; the pure rules are Core's SessionMove, the design is
// docs/superpowers/specs/2026-12-12-server-first-placement-design.md, "Restart on another machine (PR 3b)").
//
// Moves a task's latest session to another machine and resumes it there, with its conversation. One move per task at a
// time. The order is chosen so nothing is lost and nothing runs twice:
//   1. refusals that need nothing slow (no session, the target, a turn under way) come back at once, to the menu or the pipe;
//   2. the work must be on origin: checked by this PC's git for a session here, by the server for a hosted one (the leave
//      act, which also ends it there); refused with the reason, nothing stopped;
//   3. the session is ended where it runs (End here, the leave act there), so two copies never run;
//   4. the transcript is fetched (from the mirror, caught up once more, for a hosted session) and sent to the target in
//      chunks (TranscriptPut, each answered), or copied into this PC's projects folder for a move here;
//   5. the task's StartOn is set to the target, so its later sessions start there too, and the session is resumed there:
//      through HostedStarts (a resume start pinned to that server) or ClaudeSessions.ResumeWith (here).
// Each step that ends the move says why in the task's thread; the steps that went say where the session went.
//
// Threads: called on the UI thread (a menu click, the pipe); every await comes back to it, where the tasks live. The
// transcript is read off it, one chunk at a time.
public sealed class SessionMover : IDisposable
{
    // How long the server may take to check its folder and end the session, and to stage one chunk.
    static readonly TimeSpan LeaveWithin = TimeSpan.FromSeconds(90);
    static readonly TimeSpan ChunkWithin = TimeSpan.FromSeconds(60);
    // How long the mirror may take to catch up with an ended session's last bytes.
    static readonly TimeSpan CatchUpWithin = TimeSpan.FromMinutes(2);

    readonly TaskService tasks;
    readonly IRemoteLink link;
    readonly IGit git;
    readonly HostedStarts starts;
    readonly HostedTranscripts mirror;
    readonly ClaudeSessions sessions;
    readonly Func<Guid, TaskSession, string, string, TimeSpan, Task<Result<HostedActDone>>> askServer;
    readonly Func<TaskItem, TaskSession, bool> working;
    readonly Func<string?> reposFolder;
    readonly Func<string> model;
    readonly string claudeHome;
    readonly Action<string> trace;
    readonly CompositeDisposable subscriptions = new();
    // The tasks whose move is under way (UI thread), and the chunk each transfer waits on, by its move id (any thread).
    ImmutableHashSet<Guid> moving = [];
    ImmutableDictionary<Guid, TaskCompletionSource<TranscriptPutDone>> chunks = ImmutableDictionary<Guid, TaskCompletionSource<TranscriptPutDone>>.Empty;

    /// <param name="askServer">An act for a hosted session, answered by its server (HostedActSender.Ask): the leave act.</param>
    /// <param name="working">Whether Claude is in a turn on the session (ClaudeTaskActions.SessionsOf's Working).</param>
    /// <param name="claudeHome">This PC's Claude Code folder, whose projects folder a session moved here is resumed from.</param>
    public SessionMover(TaskService tasks, IRemoteLink link, IGit git, HostedStarts starts, HostedTranscripts mirror, ClaudeSessions sessions,
        Func<Guid, TaskSession, string, string, TimeSpan, Task<Result<HostedActDone>>> askServer, Func<TaskItem, TaskSession, bool> working,
        Func<string?> reposFolder, Func<string> model, string claudeHome, Action<string> trace)
    {
        this.tasks = tasks;
        this.link = link;
        this.git = git;
        this.starts = starts;
        this.mirror = mirror;
        this.sessions = sessions;
        this.askServer = askServer;
        this.working = working;
        this.reposFolder = reposFolder;
        this.model = model;
        this.claudeHome = claudeHome;
        this.trace = trace;
        // The server's answer to a chunk, on the link's pool thread: it only completes the wait, whose continuation runs on
        // the UI thread that awaited it.
        subscriptions.Add(link.FromServer.Of<TranscriptPutDone>().Subscribe(m =>
        {
            if (chunks.TryGetValue(m.Message.Move, out var waiting)) waiting.TrySetResult(m.Message);
        }));
    }

    /// <summary>
    /// The machines the task's latest session can move to now, for the "Restart on" menu; empty for a task with no session,
    /// one whose move is under way, or when no other machine can take it.
    /// </summary>
    public IReadOnlyList<MoveTarget> Targets(TaskItem task) =>
        moving.Contains(task.Id) ? [] : SessionMove.SessionOf(task).Map(s => SessionMove.Targets(s.Host, link.Servers)).GetValueOrDefault([]);

    /// <summary>
    /// `task restart &lt;id&gt; --on &lt;where&gt;` and the menu's "Restart on": the refusals that need nothing slow, at once;
    /// otherwise the move begins and the answer says so. Its steps and its end land in the task's thread.
    /// </summary>
    public Result<string> Restart(TaskItem task, string where)
    {
        if (moving.Contains(task.Id)) return Result.Failure<string>("A move of this task's session is under way already.");
        if (!task.IsOpen) return Result.Failure<string>("The task is closed; reopen it first.");
        if (SessionMove.SessionOf(task) is not { HasValue: true } found)
            return Result.Failure<string>($"The task has no session to restart. Start one where you want it: task start {task.Id} --on {where}");
        var session = found.Value;
        var target = SessionMove.Resolve(where, session.Host, link.Servers);
        if (target.IsFailure) return Result.Failure<string>(target.Error);
        if (session.IsLive && working(task, session)) return Result.Failure<string>(SessionMove.InTurnRefusal);
        // From a server, that server must be there to check its folder and end the session; from here, the folder must be.
        if (session.Host.TryGetValue(out var from) && !link.Servers.Find(from).Map(s => s.Offers(LinkFeatures.SessionMove)).GetValueOrDefault(false))
            return Result.Failure<string>($"{MachineOf(session)} is not connected (or runs an older Deskbar), so its folder cannot be checked and the session cannot leave it now.");
        if (session.Folder.Length == 0 || (!session.Hosted || target.Value.Here) && !Directory.Exists(session.Folder))
            return Result.Failure<string>($"The session's folder {session.Folder} is not on this PC any more, so it cannot move {(session.Hosted ? "here" : "from here")}.");
        moving = moving.Add(task.Id);
        trace($"session mover: {task.Id} moves {session.Id} from {MachineOf(session)} to {target.Value.Label}");
        _ = Move(task.Id, session, target.Value);
        return $"Restarting the session on {target.Value.Label}; the steps land in the task's thread.";
    }

    async Task Move(Guid taskId, TaskSession session, MoveTarget target)
    {
        var from = MachineOf(session);
        try
        {
            var moved = await (session.Hosted ? FromServer(taskId, session, target) : FromHere(taskId, session, target));
            Say(taskId, moved.Match(
                went => went,
                why => $"The session was not restarted on {target.Label}: {why}"));
            trace($"session mover: {taskId} from {from} to {target.Label}: {(moved.IsSuccess ? "moved" : moved.Error)}");
        }
        catch (Exception e)
        {
            // Every step returns a Result; a fault is still said, so a move never ends in silence.
            trace($"session mover: {taskId} failed: {e}");
            Say(taskId, $"The session was not restarted on {target.Label}: {e.Message}");
        }
        finally
        {
            moving = moving.Remove(taskId);
        }
    }

    // ---- from this PC ----

    async Task<Result<string>> FromHere(Guid taskId, TaskSession session, MoveTarget target)
    {
        var facts = await SessionHosting.ReadFacts(git, session.Folder);
        if (SessionMove.NotPushed(session.Folder, facts) is { HasValue: true } notPushed) return Result.Failure<string>(notPushed.Value);
        var hosted = SessionHosting.Folder(session.Folder, reposFolder(), facts);
        if (hosted.IsFailure) return Result.Failure<string>(hosted.Error);
        if (sessions.TranscriptOf(session) is not { HasValue: true } transcript)
            return Result.Failure<string>("its transcript is not on this PC, so there is no conversation to carry over.");
        if (session.IsLive)
        {
            var ended = await sessions.EndSession(taskId, session);
            if (ended.IsFailure) return Result.Failure<string>($"it could not be ended here first: {ended.Error}");
        }
        return await ToServer(taskId, session, target, transcript.Value, hosted.Value, "this PC");
    }

    // ---- from a server ----

    async Task<Result<string>> FromServer(Guid taskId, TaskSession session, MoveTarget target)
    {
        var from = MachineOf(session);
        // The server checks its folder and ends the session (the leave act), or says why not. Sent for an ended session too:
        // its folder may still hold work nobody pushed.
        var left = await askServer(taskId, session, HostedActKind.Leave, "", LeaveWithin);
        if (left.IsFailure) return Result.Failure<string>($"{from} did not let it go: {left.Error}");
        var transcript = await mirror.CatchUp(taskId, session, CatchUpWithin);
        if (transcript.IsFailure) return Result.Failure<string>($"it was ended on {from}, but {transcript.Error}. Open it there to go on.");
        if (target.Here) return await ToHere(taskId, session, transcript.Value, from);
        // The repo as the target clones it: this PC's folder names the repo and the branch; the work itself is the server's,
        // and the leave act checked it is on origin, so this PC's own uncommitted changes and unpushed commits do not count.
        var facts = await SessionHosting.ReadFacts(git, session.Folder);
        var hosted = SessionHosting.Folder(session.Folder, reposFolder(), facts with { Dirty = false, Ahead = 0 });
        if (hosted.IsFailure) return Result.Failure<string>(hosted.Error);
        return await ToServer(taskId, session, target, transcript.Value, hosted.Value, from);
    }

    // ---- to a server ----

    async Task<Result<string>> ToServer(Guid taskId, TaskSession session, MoveTarget target, string transcript, HostedFolder hosted, string from)
    {
        var server = target.Server.Value;
        var sent = await Upload(server, taskId, session.Id, transcript);
        if (sent.IsFailure) return Result.Failure<string>($"it was ended on {from}, but its transcript did not reach {target.Label}: {sent.Error}. Open it on {from} to go on.");
        var task = tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId);
        if (task is null || !task.IsOpen) return Result.Failure<string>("the task was closed during the move.");
        return tasks.SetStartOn(taskId, target.Word)
            .Map(() => tasks.Board.Tasks.First(t => t.Id == taskId))
            .Tap(pinned => starts.Resume(pinned, session.Folder, hosted,
                session.Id, SessionMove.ResumeArguments(session.Id, SessionMove.ResumeMessage(taskId, from, target.Label), model())))
            .Map(_ => $"Session {Short(session.Id)} left {from} and is restarting on {target.Label} with its conversation. " +
                      $"The task's sessions start on {target.Label} from now on (task start {taskId} --on auto undoes that).");
    }

    // The transcript to the server in chunks, one in flight, each answered before the next goes. The file is read a chunk at
    // a time, off the UI thread; a session ended a moment ago no longer writes to it.
    async Task<Result> Upload(Guid server, Guid taskId, string sessionId, string transcript)
    {
        var move = Guid.NewGuid();
        var length = await Task.Run(() => new FileInfo(transcript).Length);
        var pieces = SessionMove.Chunks(length);
        foreach (var (offset, count) in pieces)
        {
            var data = await Task.Run(() => ReadChunk(transcript, offset, count));
            var waiting = new TaskCompletionSource<TranscriptPutDone>(TaskCreationOptions.RunContinuationsAsynchronously);
            ImmutableInterlocked.Update(ref chunks, all => all.SetItem(move, waiting));
            try
            {
                var put = new TranscriptPut(move, taskId, sessionId, offset, TranscriptMirror.Encode(data), offset + count >= length);
                var sent = await link.ToServer(server, put);
                if (sent.IsFailure) return Result.Failure($"a chunk was not sent ({sent.Error})");
                var answered = await Task.WhenAny(waiting.Task, Task.Delay(ChunkWithin));
                if (answered != waiting.Task) return Result.Failure($"no answer to a chunk within {ChunkWithin.TotalSeconds:0} seconds");
                var done = waiting.Task.Result;
                if (done.Error is { } error) return Result.Failure(error);
                if (done.Length != offset + count) return Result.Failure($"the server holds {done.Length} bytes where {offset + count} were sent");
            }
            finally
            {
                ImmutableInterlocked.Update(ref chunks, all => all.Remove(move));
            }
        }
        trace($"session mover: {sessionId}'s transcript, {length} bytes in {pieces.Count} chunks, is on the target");
        return Result.Success();
    }

    static byte[] ReadChunk(string path, long offset, int count)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[count];
        stream.Seek(offset, SeekOrigin.Begin);
        stream.ReadExactly(bytes);
        return bytes;
    }

    // ---- to this PC ----

    async Task<Result<string>> ToHere(Guid taskId, TaskSession session, string mirrored, string from)
    {
        var folder = session.Folder;
        // The work came by origin: fetched here, so the session can bring its branch up to date (its message says how). A
        // fetch that fails (offline) only costs that; the session can fetch itself.
        var fetched = await git.Run(folder, "fetch", "origin");
        if (fetched.IsFailure) trace($"session mover: git fetch in {folder} failed: {fetched.Error}");
        var target = ClaudeTranscript.PathOf(claudeHome, folder, session.Id);
        var copied = await Task.Run(() => Result.Try(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(mirrored, target, overwrite: true);
        }, e => $"its transcript could not be put in {target}: {e.Message}"));
        if (copied.IsFailure) return Result.Failure<string>(copied.Error);
        // The session is this PC's from here on: its entries lose the server (a rejoin would keep it), then it joins as a
        // live session of this PC and is resumed with the message.
        var here = tasks.NewSession(session.Id, folder) with { Host = Maybe<Guid>.None };
        var joined = tasks.MovedHere(taskId, session.Id)
            .Bind(() => tasks.SetStartOn(taskId, SessionHosting.Here))
            .Bind(() => tasks.Join(taskId, here));
        if (joined.IsFailure) return Result.Failure<string>(joined.Error);
        var resumed = await sessions.ResumeWith(taskId, here, SessionMove.ResumeMessage(taskId, from, "this PC"), reason: WakeReason.UserStart);
        return resumed.IsFailure
            ? Result.Failure<string>($"its transcript is here, but the resume failed: {resumed.Error}. Open it to try again.")
            : $"Session {Short(session.Id)} left {from} and runs on this PC again, with its conversation. " +
              $"The task's sessions start here from now on (task start {taskId} --on auto undoes that).";
    }

    // ---- words ----

    string MachineOf(TaskSession session) =>
        session.Host.Match(id => link.Servers.Find(id).Map(SessionPlacement.NameOf).GetValueOrDefault("the other PC"), () => "this PC");

    static string Short(string sessionId) => sessionId[..Math.Min(8, sessionId.Length)];

    void Say(Guid taskId, string line) =>
        tasks.Note(taskId, line).TapError(e => trace($"session mover: no note on {taskId}: {e}"));

    public void Dispose() => subscriptions.Dispose();
}
