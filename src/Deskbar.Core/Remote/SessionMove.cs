using System.IO;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// RESTART A TASK'S SESSION ON ANOTHER MACHINE (server-first placement PR 3b, design
// docs/superpowers/specs/2026-12-12-server-first-placement-design.md, "Restart on another machine (PR 3b)").
//
// Petre, 2026-12-13: "i want to be able to restart a task under a different server", for work only one machine's network
// reaches. A move takes the task's latest session from where it runs (this PC or a paired server) to another one, and the
// conversation goes along: the transcript is copied to the target and `claude --bg --resume <id>` starts it there. His three
// calls, each enforced here or by the code that reads this:
//   1. the move resumes the session (the transcript travels, ResumeMessage tells it where it is now);
//   2. the work must be pushed first: a folder with uncommitted tracked changes, no upstream or unpushed commits refuses the
//      move with the reason (NotPushed), checked where the folder is, before anything is stopped;
//   3. (the Run button, RunCommand on the link) is the other half of this PR and has no pure logic of its own here.
//
// This file is the pure half: which machines a session can move to, what `--on <where>` names, why a folder may not move,
// the message the resumed session wakes to, how the transcript is cut into chunks, and how the server stages the chunks
// and puts the transcript where Claude Code looks for it. The App's SessionMover does the moving; RemoteHosting stages.

/// <summary>
/// A machine a session can move to: its label in a menu ("This PC" or the server's machine name), the server's id (none for
/// this PC), and the word the task's StartOn takes so later sessions start there too ("here" or the machine name).
/// </summary>
public sealed record MoveTarget(string Label, Maybe<Guid> Server, string Word)
{
    public bool Here => Server.HasNoValue;
}

public static class SessionMove
{
    /// <summary>This PC, as a target: the menu says "This PC", the pipe and StartOn say "here".</summary>
    public static readonly MoveTarget HereTarget = new("This PC", Maybe<Guid>.None, SessionHosting.Here);

    /// <summary>What a session in a turn is told: the move would cut its turn off, so it waits for him to stop it.</summary>
    public const string InTurnRefusal =
        "Claude is in a turn on this session. Stop it, or wait for the turn to end, then restart it on the other machine.";

    /// <summary>
    /// The session a move takes: the task's latest session that was not replaced by another (a copy), live or ended. None
    /// for a task no session ever joined, which has nothing to move (Start Claude starts one wherever it is set to).
    /// </summary>
    public static Maybe<TaskSession> SessionOf(TaskItem task) =>
        task.Sessions.Where(s => !s.Replaced).OrderByDescending(s => s.Joined).TryFirst();

    /// <summary>
    /// The machines the session can move to now, for the "Restart on" menu: every connected server that takes a moved
    /// session (LinkFeatures.SessionMove) except the one it runs on, in pairing order, then this PC when it runs on a server.
    /// </summary>
    public static IReadOnlyList<MoveTarget> Targets(Maybe<Guid> from, IReadOnlyList<ServerLink> servers) =>
        servers.Where(s => s.Offers(LinkFeatures.SessionMove) && !(from.HasValue && from.Value == s.Id))
            .Select(TargetOf)
            .Concat(from.HasValue ? [HereTarget] : Array.Empty<MoveTarget>())
            .ToList();

    static MoveTarget TargetOf(ServerLink server) => new(SessionPlacement.NameOf(server), server.Id, SessionPlacement.NameOf(server));

    /// <summary>
    /// What `task restart &lt;id&gt; --on &lt;where&gt;` names: "here" (any case) for this PC, or a paired server by any of its
    /// machine names (SessionPlacement.NamesOf, case ignored) or its id. Labels do not count: a move goes to one machine. A
    /// failure says why the move cannot go there now, before anything is stopped.
    /// </summary>
    public static Result<MoveTarget> Resolve(string where, Maybe<Guid> from, IReadOnlyList<ServerLink> servers)
    {
        var word = where.Trim();
        if (word.Length == 0) return Result.Failure<MoveTarget>("Say where to restart it: a server's machine name, or here.");
        if (word.Equals(SessionHosting.Here, StringComparison.OrdinalIgnoreCase))
            return from.HasValue ? HereTarget : Result.Failure<MoveTarget>("The session already runs on this PC.");
        var named = servers.Where(s => Guid.TryParse(word, out var id)
                ? s.Id == id
                : SessionPlacement.NamesOf(s).Contains(word, StringComparer.OrdinalIgnoreCase))
            .ToList();
        return named switch
        {
            [] => Result.Failure<MoveTarget>(servers.Count == 0
                ? $"This PC is paired with no server, so there is no {word} to restart it on."
                : $"No paired server is called {word}. This PC is paired with {string.Join(", ", servers.Select(SessionPlacement.NameOf))}."),
            [var one] when from.HasValue && from.Value == one.Id => Result.Failure<MoveTarget>($"The session already runs on {SessionPlacement.NameOf(one)}."),
            [var one] when one.Status.State != LinkState.Connected =>
                Result.Failure<MoveTarget>($"{SessionPlacement.NameOf(one)} is not connected, so the session cannot move there now."),
            [var one] when !one.Offers(LinkFeatures.SessionMove) =>
                Result.Failure<MoveTarget>($"{SessionPlacement.NameOf(one)} runs a Deskbar that cannot take a moved session yet; update it there first."),
            [var one] => TargetOf(one),
            var several => Result.Failure<MoveTarget>(
                $"More than one paired server is called {word}. Name it by id: {string.Join(", ", several.Select(s => s.Id))}."),
        };
    }

    /// <summary>
    /// Why the work in <paramref name="folder"/> would stay behind if the session moved (Petre's call 2: no silent loss):
    /// uncommitted tracked changes, a branch with no upstream, or commits not pushed. None when everything is on origin.
    /// Untracked files do not count, as for a start on a server (SessionHosting.FolderFacts).
    /// </summary>
    public static Maybe<string> NotPushed(string folder, SessionHosting.FolderFacts facts) =>
        facts.Dirty ? $"{folder} has uncommitted changes. Commit and push them first, or they would stay behind."
        : facts.Upstream.HasNoValue ? $"{folder} is on a branch with no upstream. Push it first, or its commits would stay behind."
        : facts.Ahead > 0 ? $"{folder} has {facts.Ahead} commit{(facts.Ahead == 1 ? "" : "s")} not pushed. Push first, or they would stay behind."
        : Maybe<string>.None;

    /// <summary>
    /// The message the session wakes to on the target: where it was and where it is now, that its work came by origin (so
    /// it brings its branch up to date before going on), and the task's line, so a copy the resume starts under a new id
    /// joins the task by its first prompt as any copy does (SessionKeeper.TaskLine).
    /// </summary>
    public static string ResumeMessage(Guid taskId, string from, string to) =>
        $"Deskbar moved this session from {from} to {to} (Restart on). Its folder here is a different checkout: your work " +
        $"reached it only through origin. Run git fetch and bring your branch up to date (git status, git pull --ff-only, or " +
        $"check out the branch you pushed) before you go on, then carry on with the task.\n{SessionKeeper.TaskLine(taskId)}";

    /// <summary>
    /// The arguments of the resume on a server: a background resume with the message, and the options a task session starts
    /// with (model, the 400K window, Remote Control off, the bypass mode in the cycle), since the server has no saved options
    /// for the session's job (ClaudeStart.AutoCompact explains them). Flags on a resume may bring the session up under a new
    /// id; the server's rows name whatever id it got, and that one joins the task.
    /// </summary>
    public static IReadOnlyList<string> ResumeArguments(string sessionId, string message, string model) =>
        ["--bg", "--model", model, .. ClaudeStart.AutoCompact, "--settings", ClaudeStart.RemoteControlOff, ClaudeStart.BypassInCycle,
            "--resume", sessionId, message];

    /// <summary>
    /// The chunks a transcript of <paramref name="length"/> bytes goes in: offset and count, each at most
    /// <paramref name="budget"/>, in order. An empty file is one empty chunk, so the server still gets a Last.
    /// </summary>
    public static IReadOnlyList<(long Offset, int Count)> Chunks(long length, int budget = TranscriptMirror.Budget) =>
        length <= 0
            ? [(0L, 0)]
            : Enumerable.Range(0, (int)((length + budget - 1) / budget))
                .Select(i => ((long)i * budget, (int)Math.Min(budget, length - (long)i * budget)))
                .ToList();

    // ---- the server's side: staging and placing ----

    /// <summary>Where the server stages a moved session's transcript until its start: one file per session id.</summary>
    public static string StagedPath(string movesFolder, string sessionId) => Path.Combine(movesFolder, sessionId + ".jsonl");

    /// <summary>
    /// Writes one chunk into the staged file: from the start again at offset 0, appended at the file's end, and refused
    /// anywhere else (a gap or an overlap: the client starts the move over). A session id that is not a plain name is
    /// refused, so a client cannot write outside the folder. The staged length afterwards.
    /// </summary>
    public static Result<long> Stage(string movesFolder, TranscriptPut put)
    {
        if (!TranscriptMirror.IsSessionId(put.SessionId)) return Result.Failure<long>($"refused the session id {put.SessionId}");
        byte[] bytes;
        try
        {
            bytes = TranscriptMirror.Decode(put.Data);
        }
        catch (FormatException)
        {
            return Result.Failure<long>("unreadable bytes");
        }
        var path = StagedPath(movesFolder, put.SessionId);
        return Result.Try(() =>
        {
            var held = File.Exists(path) ? new FileInfo(path).Length : 0;
            if (put.Offset != 0 && put.Offset != held)
                throw new InvalidDataException($"a chunk at {put.Offset} does not follow the {held} bytes staged");
            Directory.CreateDirectory(movesFolder);
            using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read | FileShare.Delete);
            if (put.Offset == 0) stream.SetLength(0);
            stream.Seek(put.Offset, SeekOrigin.Begin);
            stream.Write(bytes);
            return stream.Length;
        }, e => e.Message);
    }

    /// <summary>
    /// The staged transcript put where Claude Code reads it for a resume (<paramref name="target"/>, ClaudeTranscript.PathOf
    /// for the folder the start prepared), replacing an older copy there (the session may have run on this machine before,
    /// and the staged one is newer), and the staged file removed. A failure when nothing was staged and no transcript is
    /// there either: the resume would find nothing to continue.
    /// </summary>
    public static Result Place(string staged, string target) =>
        File.Exists(staged)
            ? Result.Try(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(staged, target, overwrite: true);
                File.Delete(staged);
            }, e => $"the moved transcript could not be put in place: {e.Message}")
            : File.Exists(target)
                ? Result.Success()
                : Result.Failure("the session's transcript did not arrive from the other PC, so there is nothing to resume");
}
