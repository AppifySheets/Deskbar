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
//   2. the work must be pushed first: a folder the session worked in with uncommitted tracked changes, or commits no branch
//      on origin has, refuses the move with the reason (WorkFolders, NotPushed), checked where the folders are, before
//      anything is stopped;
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
    /// What a session that asked to be moved (`task restart --after-turn`) is told when the move did not happen and it still
    /// runs where it was (Deskbar-reports #205). It ended its turn trusting the move, so without this it sits idle until
    /// the stalled ask. <paramref name="where"/> is the word it typed after --on, for the command to run again.
    /// </summary>
    public static string NotMoved(Guid taskId, string machine, string label, string where, string why) =>
        $"the restart on {label} you asked for did not happen, so you still run on {machine}. Why: {why.TrimEnd('.', ' ')}. "
        + "Go on with whatever this machine can do. If the rest needs the move, clear that reason first, then run "
        + $"deskbar.cmd task restart {taskId} --on {where} --after-turn again and end your turn. "
        + "If you cannot clear it, say so with task ask.";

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
            .Select(s => TargetOf(s, servers))
            .Concat(from.HasValue ? [HereTarget] : Array.Empty<MoveTarget>())
            .ToList();

    static MoveTarget TargetOf(ServerLink server, IReadOnlyList<ServerLink> servers) =>
        new(SessionPlacement.NameOf(server), server.Id, PinFor(server, servers));

    /// <summary>
    /// The word the task's StartOn takes so its later sessions start on this server (review of PR 3b): its machine name
    /// while that name can only mean this server, otherwise its id, which placement matches too (SessionPlacement.Matches).
    /// A name that is a keyword (a machine called "server" or "here"), not a plain name, or another server's name or label
    /// would send the task's sessions somewhere else.
    /// </summary>
    public static string PinFor(ServerLink server, IReadOnlyList<ServerLink> servers) =>
        SessionPlacement.NameOf(server) is var name
        && SessionHosting.IsName(name) && !SessionHosting.IsKeyword(name)
        && !servers.Any(other => other.Id != server.Id && SessionPlacement.Matches(other, name))
            ? name
            : server.Id.ToString();

    /// <summary>
    /// What `task restart &lt;id&gt; --on &lt;where&gt;` names: "here" (any case) or this PC's own machine name for this PC, or
    /// a paired server by any of its machine names (SessionPlacement.NamesOf, case ignored) or its id. Labels do not count:
    /// a move goes to one machine. A failure says why the move cannot go there now, before anything is stopped.
    /// </summary>
    // THIS PC BY ITS NAME (Deskbar-reports #140 and #142). The briefing of a session on a server names the PC that keeps the
    // task list ("Deskbar moves this conversation to DESKTOP-X"), so a session that read it typed `--on DESKTOP-X` and was
    // refused with "No paired server is called DESKTOP-X". The machine name means this PC, as it does for a pin
    // (SessionPlacement's "THIS PC BY NAME OR LABEL"), and wins over a paired server of the same name the same way. A
    // label does not: a move goes to one machine, and a label may name several.
    // `thisPc` is null in the callers that know no name, where only "here" names this PC.
    public static Result<MoveTarget> Resolve(string where, Maybe<Guid> from, IReadOnlyList<ServerLink> servers, ThisPc? thisPc = null)
    {
        var word = where.Trim();
        if (word.Length == 0) return Result.Failure<MoveTarget>("Say where to restart it: a server's machine name, or here.");
        if (word.Equals(SessionHosting.Here, StringComparison.OrdinalIgnoreCase) || (thisPc ?? ThisPc.Unknown).IsNamed(word))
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
            [var one] => TargetOf(one, servers),
            var several => Result.Failure<MoveTarget>(
                $"More than one paired server is called {word}. Name it by id: {string.Join(", ", several.Select(s => s.Id))}."),
        };
    }

    /// <summary>
    /// What git says about the work in one folder, for a move (review of PR 3b): whether tracked files have uncommitted
    /// changes (untracked files do not count, as for a start on a server), and how many commits HEAD has that no branch on
    /// origin has (`git rev-list --count HEAD --not --remotes=origin`, less those whose patch origin's default branch
    /// already carries: NotLanded), none when git could not tell. Not the branch's
    /// upstream: a detached worktree (the one a server makes for a task) has none and loses nothing, and a branch pushed
    /// under another name is on origin all the same. <see cref="NotARepo"/>: the folder is in no git repo, so it holds no
    /// commits to lose (a session's cwd may be any folder). <see cref="Problem"/>: what git said when it could not tell.
    /// </summary>
    public sealed record WorkFacts(bool Dirty, Maybe<int> NotOnOrigin)
    {
        public bool NotARepo { get; init; }
        public string? Problem { get; init; }
        /// <summary>The changed tracked files git named (ChangedFiles), for the refusal's words; empty when not read.</summary>
        public IReadOnlyList<string> Changed { get; init; } = [];
    }

    /// <summary>The folder's WorkFacts as git tells them (second review of PR 3b: a git failure is said as one, not read as dirty).</summary>
    public static async Task<WorkFacts> ReadWork(IGit git, string folder)
    {
        var inside = await git.Run(folder, "rev-parse", "--is-inside-work-tree").ConfigureAwait(false);
        if (inside.IsFailure && inside.Error.Contains("not a git repository", StringComparison.OrdinalIgnoreCase))
            return new WorkFacts(false, 0) { NotARepo = true };
        if (inside.IsFailure) return new WorkFacts(false, Maybe<int>.None) { Problem = inside.Error.Trim() };
        var status = await git.Run(folder, "status", "--porcelain", "--untracked-files=no").ConfigureAwait(false);
        if (status.IsFailure) return new WorkFacts(false, Maybe<int>.None) { Problem = status.Error.Trim() };
        var count = await git.Run(folder, "rev-list", "--count", "HEAD", "--not", "--remotes=origin").ConfigureAwait(false);
        // Deskbar task 203b7362: a file whose only change is its line endings is not work (on IT-PC094 on 2026-12-14 the
        // one thing holding a move was src/docker/docker_setup.sh, identical but for CRLF). Status lists such a file, so
        // when it lists anything the changes are read again ignoring CR at line ends (WorkCarry.Changed); status alone
        // stays the answer when that read fails (a repo with no commit yet has no HEAD to diff against).
        var changed = ChangedFiles(status.Value) is { Count: > 0 } listed
            && await WorkCarry.Changed(git, folder).ConfigureAwait(false) is { IsSuccess: true } real
            ? real.Value
            : ChangedFiles(status.Value);
        var lacking = count.IsSuccess && int.TryParse(count.Value.Trim(), out var n) ? n : Maybe<int>.None;
        return new WorkFacts(changed.Count > 0,
            lacking.HasValue && lacking.Value > 0 ? await NotLanded(git, folder, lacking.Value).ConfigureAwait(false) : lacking)
        {
            Problem = count.IsFailure ? count.Error.Trim() : null,
            Changed = changed,
        };
    }

    // COMMITS WHOSE CHANGE IS ALREADY ON ORIGIN UNDER ANOTHER ID (Deskbar task 36b6e5e1, 2026-12-14). A session in
    // personalized-health's worktree remote-main-64e553b9 on IT-PC094 was refused a move with "has 1 commit that no branch
    // on origin has", and nothing was lost: its pull request had been merged with "Rebase and merge", which puts a COPY of
    // each commit on main, with a new id, and then deletes the branch. `rev-list HEAD --not --remotes=origin` knows commits
    // only by id, so the original stayed "not on origin" for good (measured: `git cherry -v origin/main HEAD` marked it
    // "-", its patch already upstream). Every repo here merges that way, so every worktree a merged pull request leaves
    // behind said this.
    //
    // So the commits the id count finds are checked once more against origin's default branch by PATCH
    // (`rev-list --right-only --cherry-pick <default>...HEAD`, the test `git cherry` makes): one whose diff main already
    // carries is not work that would stay behind. Only the default branch, read locally (origin/HEAD, else origin/main,
    // else origin/master), never over the network: a move waits on this. A rebase that had to resolve a conflict changes
    // the diff, so such a commit still counts, and so does a merge commit (patch-id has none for a merge: a branch that
    // took "Update branch" before its rebase-merge still keeps its merge); the refusal's words say removing the worktree
    // clears it. Patch-id is looser than equal content in one way (review of the fix, measured): it ignores whitespace and
    // takes any two empty commits as one, so a commit that ONLY re-indents what main also re-indented, or an empty one,
    // can pass as landed. What would be lost then is whitespace or a message, and only when every such commit is of that
    // kind; accepted. Any git failure here keeps the id count: a refusal too many is safe, a lost commit is not.
    static async Task<Maybe<int>> NotLanded(IGit git, string folder, int byId)
    {
        var target = await DefaultBranchRef(git, folder).ConfigureAwait(false);
        if (target.HasNoValue) return byId;
        var notOnOrigin = await git.Run(folder, "rev-list", "HEAD", "--not", "--remotes=origin").ConfigureAwait(false);
        var notOnDefault = await git.Run(folder, "rev-list", "--right-only", "--cherry-pick", $"{target.Value}...HEAD").ConfigureAwait(false);
        if (notOnOrigin.IsFailure || notOnDefault.IsFailure) return byId;
        // A commit counts when no origin branch has its id AND the default branch has no commit with its patch.
        var unlanded = Ids(notOnDefault.Value);
        return Ids(notOnOrigin.Value).Count(unlanded.Contains);
    }

    // The commit ids `git rev-list` prints, one per line.
    static IReadOnlySet<string> Ids(string revList) =>
        revList.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);

    // Origin's default branch as this clone knows it, as a ref to compare with, or none; never asks origin.
    static async Task<Maybe<string>> DefaultBranchRef(IGit git, string folder)
    {
        var head = await git.Run(folder, "symbolic-ref", "refs/remotes/origin/HEAD").ConfigureAwait(false);
        var named = head.IsSuccess ? SessionHosting.DefaultBranchFromSymbolicRef(head.Value).Map(b => $"refs/remotes/origin/{b}") : Maybe<string>.None;
        // origin/HEAD can name a branch that was pruned (a default renamed from master to main), so each candidate must exist.
        foreach (var candidate in named.ToList().Concat(["refs/remotes/origin/main", "refs/remotes/origin/master"]))
            if ((await git.Run(folder, "rev-parse", "--verify", "--quiet", candidate).ConfigureAwait(false)).IsSuccess)
                return candidate;
        return Maybe<string>.None;
    }

    // THE CHANGED FILES THAT COUNT AS WORK (Deskbar task deeb36dd, 2026-12-14). A restart of a session waiting on its start
    // question on a server was refused three times with "has uncommitted changes. Commit and push them first", which named
    // no file, so nobody could tell what held it, and nobody could commit them either: the session there had not begun.
    // Two things follow. The refusal names the files (NotPushed). And Claude Code's per-machine settings file,
    // .claude\settings.local.json, is not work: Deskbar writes it itself on the server when the MCP servers' question is
    // answered from the task (McpApprovalFile), and in a repo that tracks it that write alone made the folder "dirty" for
    // good. It is never carried by origin on purpose, so leaving it behind loses nothing.
    static readonly string[] PerMachine = [".claude/settings.local.json"];

    /// <summary>Whether a repo-relative path is a per-machine file that is never work (see above).</summary>
    public static bool IsPerMachine(string path) => PerMachine.Contains(path.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The paths `git status --porcelain` lists (its "XY path" lines; a rename's new path), without the per-machine files
    /// above. Quoted paths are kept as git quotes them: they are only shown.
    /// </summary>
    public static IReadOnlyList<string> ChangedFiles(string porcelain) =>
        porcelain.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r'))
            .Where(line => line.Length > 3)
            .Select(line => line[3..])
            .Select(path => path.Contains(" -> ", StringComparison.Ordinal) ? path[(path.IndexOf(" -> ", StringComparison.Ordinal) + 4)..] : path)
            .Select(path => path.Trim('"'))
            .Where(path => !IsPerMachine(path))
            .ToList();

    // The changed files for the refusal: the first few, and how many more.
    static string Named(IReadOnlyList<string> changed) => WorkCarry.Named(changed);

    /// <summary>
    /// Why the work in <paramref name="folder"/> would stay behind if the session moved (Petre's call 2: no silent loss):
    /// uncommitted tracked changes, or commits no branch on origin has, or git could not tell. None when it is all on origin,
    /// or the folder is in no repo.
    /// </summary>
    public static Maybe<string> NotPushed(string folder, WorkFacts facts) =>
        facts.NotARepo ? Maybe<string>.None
        : facts.Dirty ? $"{folder} has uncommitted changes{Named(facts.Changed)}. Commit and push them first, or they would stay behind."
        : facts.NotOnOrigin.HasNoValue
            ? $"git could not tell whether {folder} holds work origin lacks ({(string.IsNullOrEmpty(facts.Problem) ? "no reason given" : facts.Problem)}), so the session stays where it is."
        : facts.NotOnOrigin.Value > 0
            ? $"{folder} has {facts.NotOnOrigin.Value} commit{(facts.NotOnOrigin.Value == 1 ? "" : "s")} that no branch on origin has. Push first, or " +
              "they would stay behind. A worktree whose branch was merged, and had a commit changed on the way in, says this too: removing that worktree clears it."
        : Maybe<string>.None;

    /// <summary>
    /// Whether a leave act's failure is the server's NotPushed refusal (work would stay behind, or git could not tell), as
    /// opposed to the link failing or the server not answering (Deskbar-reports #104: only the refusal is overridden toward
    /// this PC, SessionMover.HereAnyway).
    /// </summary>
    public static bool IsWorkRefusal(string error) =>
        error.Contains("would stay behind", StringComparison.Ordinal)
        || error.StartsWith("git could not tell whether", StringComparison.Ordinal);

    /// <summary>
    /// A NotPushed refusal's first sentence, what is there, without its advice ("Commit and push them first, ..."), for a
    /// line that says the move went anyway. The folder path holds dots but never ". ".
    /// </summary>
    public static string WhatStayed(string refusal) =>
        refusal.IndexOf(". ", StringComparison.Ordinal) is var cut and > 0 ? refusal[..cut] : refusal.TrimEnd('.');

    /// <summary>
    /// The message a session brought to this PC against its server's refusal is resumed with (Deskbar-reports #104): unlike
    /// ResumeMessage's, its work did NOT all reach origin, so it is told where that work stayed.
    /// </summary>
    public static string ResumeAgainstRefusal(Guid taskId, string from, string stayed) =>
        $"Deskbar moved this session from {from} to this PC (Restart on) although {from} refused: {stayed}. That work did NOT " +
        $"come with it: it is still in the session's folder on {from}, and this folder has only what reached origin. Run git " +
        $"fetch and look at what you have here (git status, git log) before you go on; redo or recover what is missing, or " +
        $"tell the person what stayed on {from} if it matters.\n{SessionKeeper.TaskLine(taskId)}";

    /// <summary>
    /// The message a session continued on this PC because its server stayed out of reach is resumed with (Deskbar task
    /// b7135fd2, HostedActQueue.AwayTooLong): nothing could be checked or carried from <paramref name="from"/>, so the
    /// session is told its conversation may end a little early, its work there may not have reached origin, and then gets
    /// the comments that waited for it (<paramref name="comments"/>, the messages as they were composed for the server).
    /// </summary>
    public static string ContinuedHereMessage(Guid taskId, string from, string comments) =>
        $"Deskbar continued this session on this PC because {from}, where it ran, has been out of reach for a while. Nothing " +
        $"could be checked or brought from {from}: your conversation here is the copy this PC last had, so its very last " +
        $"steps may be missing, and any work you did not push is still in the session's folder there. This folder is a " +
        $"different checkout: run git fetch and look at what you have (git status, git log) before you change anything, and " +
        $"make a worktree of your own from the branch you pushed, or from origin's default branch, if you need one. If " +
        $"something that stayed on {from} matters, say so on the task.\n{SessionKeeper.TaskLine(taskId)}\n\n" +
        $"Then answer what came for you while {from} was away:\n\n{comments}";

    // A folder as text that compares whichever separators git or Windows wrote it with (git prints D:/x, Windows D:\x).
    static string Comparable(string folder) => folder.Replace('\\', '/').TrimEnd('/');

    /// <summary>
    /// The message a session brought to this PC without the work it carried is resumed with (Deskbar task 203b7362): the
    /// work could not be fetched or did not apply here, so it is told where that work is.
    /// </summary>
    public static string ResumeWithoutWork(Guid taskId, string from, string why) =>
        $"Deskbar moved this session from {from} to this PC (Restart on), but {why}. That work did NOT come with it: it is still " +
        $"in the session's folder on {from} (and in a backup ref under {WorkCarry.BackupRefs} there), and this folder has only " +
        $"what reached origin. Run git fetch and look at what you have here (git status, git log) before you go on; redo or " +
        $"recover what is missing, or tell the person what stayed on {from} if it matters.\n{SessionKeeper.TaskLine(taskId)}";

    /// <summary>
    /// Every folder whose work a move checks (review of PR 3b): the folder the session joined from, the folder its
    /// transcript last worked in, and every worktree it worked in (WorktreeOwnership.WorkedIn). A session that entered a
    /// worktree after joining commits there, not in the folder it joined from. Distinct, case ignored, empty ones left out.
    /// </summary>
    public static IReadOnlyList<string> WorkFolders(string joined, IEnumerable<string> transcriptLines)
    {
        var lines = transcriptLines.ToList();
        return new[] { joined }
            .Concat(LastCwd(lines).Match(cwd => new[] { cwd }, () => []))
            .Concat(WorktreeOwnership.WorkedIn(lines))
            .Select(folder => folder.TrimEnd('\\', '/'))
            .Where(folder => folder.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The working folder of the transcript's last line that names one (its "cwd"), none when no line does.</summary>
    public static Maybe<string> LastCwd(IEnumerable<string> transcriptLines) =>
        transcriptLines.Reverse().Select(CwdOf).FirstOrDefault(cwd => cwd.HasValue);

    /// <summary>
    /// The first folder of <paramref name="folders"/> that holds work origin does not have, with why; none when all of them
    /// are pushed. A folder that is not there (<paramref name="exists"/>) holds nothing to lose and is passed over.
    /// </summary>
    public static async Task<Maybe<string>> Unpushed(IGit git, IEnumerable<string> folders, Func<string, bool> exists) =>
        (await Held(git, folders, exists).ConfigureAwait(false)).Select(held => held.Why).TryFirst();

    /// <summary>
    /// Every folder of <paramref name="folders"/> that holds work origin does not have, with why (NotPushed), in order;
    /// empty when all of them are pushed. A folder that is not there is passed over. Deskbar task 203b7362: a move carries
    /// the work of ONE folder (CarryFolder), so it needs them all, not the first.
    /// </summary>
    public static async Task<IReadOnlyList<(string Folder, string Why, WorkFacts Facts)>> Held(IGit git, IEnumerable<string> folders, Func<string, bool> exists)
    {
        // Each checkout once, by its top folder (review): a session whose last cwd was W\src read W twice, and a move then
        // refused "2 folders hold work" for one worktree. A folder git cannot place stays as it is.
        var held = new List<(string, string, WorkFacts)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var named in folders.Where(exists))
        {
            var top = await git.Run(named, "rev-parse", "--show-toplevel").ConfigureAwait(false);
            var folder = top.IsSuccess && top.Value.Trim() is { Length: > 0 } root ? root.Replace('/', Path.DirectorySeparatorChar).TrimEnd('\\', '/') : named;
            if (!seen.Add(folder)) continue;
            var facts = await ReadWork(git, folder).ConfigureAwait(false);
            if (NotPushed(folder, facts) is { HasValue: true } why) held.Add((folder, why.Value, facts));
        }
        return held;
    }

    /// <summary>
    /// The held folders a move from this PC answers for (Deskbar-reports #170), and the ones it leaves where they are.
    /// When the session last worked in a worktree (<paramref name="lastWorktree"/>), the main checkout of that worktree's
    /// repo is set aside: Held reads it because the session joined from it, but its changes are another session's or hand
    /// edits, the session resumes from its worktree, and nothing of the main checkout moves or is touched. Before this, a
    /// clean, pushed worktree session was refused over two modified files in the main checkout, with a refusal that itself
    /// said the folder was not the one the session resumes from. Every other held folder stays: work in the worktree is
    /// carried, and work in some other folder still refuses (CarryFolder). With no last worktree nothing is set aside,
    /// since then the main checkout is where the session worked (SendFolder sends it).
    ///
    /// Only UNCOMMITTED changes are set aside (review): a main checkout with commits origin lacks, or one git could not
    /// read, still refuses, because local commits on its branch are far likelier the session's own than stray edits are.
    /// What is set aside is said in the task's thread (SessionMover), so nobody reads the move as having taken it along.
    /// </summary>
    public static (IReadOnlyList<(string Folder, string Why, WorkFacts Facts)> Moving, IReadOnlyList<(string Folder, string Why, WorkFacts Facts)> Stays)
        MovingHeld(IReadOnlyList<(string Folder, string Why, WorkFacts Facts)> held, Maybe<string> lastWorktree)
    {
        var main = lastWorktree.Bind(WorktreeOwnership.MainCheckoutOf).Map(Comparable);
        bool Stays((string Folder, string Why, WorkFacts Facts) h) =>
            main.HasValue && h.Facts.NotOnOrigin.GetValueOrDefault(-1) == 0 && !h.Facts.NotARepo && h.Facts.Problem is null
            && string.Equals(Comparable(h.Folder), main.Value, StringComparison.OrdinalIgnoreCase);
        return (held.Where(h => !Stays(h)).ToList(), held.Where(Stays).ToList());
    }

    /// <summary>
    /// The worktree a session's transcript last worked in (its last cwd, when that is inside a worktree), as git places it;
    /// none when the last cwd is not in a worktree, or the worktree is no longer on this PC.
    /// </summary>
    /// <remarks>
    /// Git places it, not the path (Deskbar task 0e6b8b68): WorktreeOwnership.WorktreeRoot stops at the first folder under
    /// <c>worktrees\</c>, so a nested name (<c>worktrees\a\b</c>) read as the plain folder <c>worktrees\a</c>, which git
    /// places in the repo's main checkout, and a move resumed the session there on the default branch instead of on its
    /// worktree's branch. So git is asked for the top folder of the nearest folder of the last cwd that still exists (the
    /// cwd may be a subfolder the session since deleted), walking up no further than WorktreeRoot. A top folder that is
    /// not a worktree (the worktree was removed and only a plain folder is left) is no last worktree. When git cannot read
    /// the folder at all, WorktreeRoot stands, as before this.
    /// </remarks>
    public static async Task<Maybe<string>> LastWorktree(IGit git, IEnumerable<string> transcriptLines, Func<string, bool> exists)
    {
        if (!LastCwd(transcriptLines).Where(WorktreeOwnership.IsWorktree).TryGetValue(out var cwd)) return Maybe<string>.None;
        var root = WorktreeOwnership.WorktreeRoot(cwd).Replace('/', '\\').TrimEnd('\\');
        // The cwd and each folder above it, down to the worktree root: the first that is still there is asked.
        var standing = Ancestors(cwd.Replace('/', '\\').TrimEnd('\\'))
            .TakeWhile(folder => folder.Length >= root.Length)
            .FirstOrDefault(exists);
        if (standing is null) return Maybe<string>.None;
        var top = await git.Run(standing, "rev-parse", "--show-toplevel").ConfigureAwait(false);
        return top.IsFailure ? root
            : top.Value.Trim().Replace('/', '\\').TrimEnd('\\') is { Length: > 0 } placed && WorktreeOwnership.IsWorktree(placed) ? placed
            : Maybe<string>.None;
    }

    // A backslashed folder and each one above it, nearest first. Cut at backslashes by hand, not Path.GetDirectoryName:
    // Core's tests also run on Linux, where a backslash is no separator and the walk would stop at the folder itself.
    internal static IEnumerable<string> Ancestors(string folder)
    {
        for (var at = folder; at.Length > 0; at = at.LastIndexOf('\\') is var cut and > 0 ? at[..cut] : "")
            yield return at;
    }

    /// <summary>
    /// The first work an earlier session of a task left on this PC that a fresh hosted start would leave behind, with why;
    /// none when it left nothing. The folders are the ones a move checks (WorkFolders), and a move's rule applies to them
    /// (MovingHeld): the repo's main checkout of the worktree the session last worked in does not count.
    /// </summary>
    /// <remarks>
    /// Deskbar task 0e6b8b68, the same refusal as Deskbar-reports #170 in another command: a session joins from the repo's
    /// main checkout and then works in a worktree, so the main checkout is one of its WorkFolders. A new hosted start of
    /// the task checked them all with Unpushed, and any uncommitted change in the main checkout (another session's, or a
    /// hand edit) refused it with "an earlier session of this task left work here", though the session's own worktree was
    /// clean and pushed. Each earlier session is judged on its own, with its own last worktree, since one session's
    /// worktree says nothing about whether another session worked in the main checkout itself. A start carries nothing,
    /// so whatever MovingHeld keeps still refuses, whichever folder it is in.
    ///
    /// A last worktree that is gone from this PC (removed after the session's last turn) still sets its main checkout
    /// aside: the transcript says the session last worked there, and MovingHeld needs only the path to name the main
    /// checkout. A move differs: there the last worktree is also the folder the session resumes from, so it must exist.
    ///
    /// A session that worked in the main checkout itself answers only for the uncommitted changes it made there
    /// (Deskbar-reports #176): <paramref name="edited"/> gets a checkout and its changed files and returns those
    /// (SessionEdits). A worktree is the session's own, so everything in it counts, and so do commits origin lacks.
    /// </remarks>
    public static async Task<Maybe<string>> LeftBehind(IGit git, string joined, IReadOnlyList<string> transcriptLines, Func<string, bool> exists,
        Func<string, IReadOnlyList<string>, IReadOnlyList<string>> edited)
    {
        var lastWorktree = (await LastWorktree(git, transcriptLines, exists).ConfigureAwait(false))
            .Or(() => LastCwd(transcriptLines).Where(WorktreeOwnership.IsWorktree).Map(WorktreeOwnership.WorktreeRoot));
        var held = await Held(git, WorkFolders(joined, transcriptLines), exists).ConfigureAwait(false);
        return MovingHeld(held, lastWorktree).Moving
            .Select(h => !h.Facts.Dirty || WorktreeOwnership.IsWorktree(h.Folder) ? h.Why
                : edited(h.Folder, h.Facts.Changed) is var own ? NotPushed(h.Folder, h.Facts with { Dirty = own.Count > 0, Changed = own })
                : Maybe<string>.None)
            .TryFirst(why => why.HasValue)
            .Bind(why => why);
    }

    /// <summary>
    /// The folder whose work a move carries (Deskbar task 203b7362), or why it cannot carry it and refuses as before: the
    /// work must all be in <paramref name="sent"/>, the folder the session resumes from on the target, and git must have
    /// read it (a folder git could not read says nothing about what it holds). None when nothing is held: nothing to carry.
    /// </summary>
    public static Result<Maybe<string>> CarryFolder(IReadOnlyList<(string Folder, string Why, WorkFacts Facts)> held, string sent) =>
        held switch
        {
            [] => Maybe<string>.None,
            [var one] when one.Facts.NotOnOrigin.HasNoValue => Result.Failure<Maybe<string>>(one.Why),
            [var one] when string.Equals(Comparable(one.Folder), Comparable(sent), StringComparison.OrdinalIgnoreCase)
                => Maybe.From(one.Folder),
            [var one] => Result.Failure<Maybe<string>>($"{one.Why} It is not the folder the session resumes from ({sent}), so a move cannot carry it."),
            var several => Result.Failure<Maybe<string>>(
                $"{string.Join(" ", several.Select(h => h.Why))} A move carries the work of one folder, and {several.Count} hold some."),
        };

    /// <summary>
    /// The folder a move from this PC has the target prepare, the one the session resumes from there (Deskbar task
    /// 4f327f4a, 2026-12-15). When exactly one folder holds work origin lacks, that folder: it is where the session did its
    /// work, and the only folder whose work the move can carry (CarryFolder). Otherwise the worktree the transcript last
    /// worked in (<paramref name="lastWorktree"/>), or else the folder the session joined from.
    /// </summary>
    /// <remarks>
    /// Why the held folder wins over the last cwd: a session of the GEPHA repo worked in its worktree
    /// (.claude\worktrees\web-367-migration) and left a change there, but its transcript's last cwd was back in the main
    /// checkout, so the target was to prepare the main checkout and the move refused: "It is not the folder the session
    /// resumes from, so a move cannot carry it." Claude Code's shell can go back to the folder a session started in, so a
    /// last cwd outside the worktree says little about where the work is. A folder git could not read is still sent and
    /// still refused by CarryFolder with git's reason, as before.
    ///
    /// Only a worktree wins over a last worktree (review): the folder the session joined from, usually the repo's main
    /// checkout, is always checked, and stray changes there by another session or by hand are not this session's work, so
    /// the session is never resumed away from its branch with someone else's edits. Such a main checkout does not refuse
    /// the move either (Deskbar-reports #170): MovingHeld sets it aside before this is asked.
    /// </remarks>
    public static string SendFolder(IReadOnlyList<(string Folder, string Why, WorkFacts Facts)> held, Maybe<string> lastWorktree, string joined) =>
        held is [var one] && (lastWorktree.HasNoValue || WorktreeOwnership.IsWorktree(one.Folder))
            ? one.Folder
            : lastWorktree.GetValueOrDefault(joined);

    /// <summary>
    /// A transcript's lines, read while Claude Code may still be writing it (shared for writing and deleting), none when it
    /// cannot be read. Read off the UI thread: a long session's transcript runs to tens of megabytes.
    /// </summary>
    public static IReadOnlyList<string> LinesOf(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line) lines.Add(line);
            return lines;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // The cwd of one transcript line, none when the line is not JSON or has no string cwd.
    static Maybe<string> CwdOf(string line)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(line);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("cwd", out var cwd)
                && cwd.ValueKind == System.Text.Json.JsonValueKind.String
                && cwd.GetString() is { Length: > 0 } text
                ? text
                : Maybe<string>.None;
        }
        catch (System.Text.Json.JsonException)
        {
            return Maybe<string>.None;
        }
    }

    /// <summary>
    /// The message the session wakes to on the target: where it was and where it is now, that its work came by origin (so
    /// it brings its branch up to date before going on), and the task's line, so a copy the resume starts under a new id
    /// joins the task by its first prompt as any copy does (SessionKeeper.TaskLine).
    /// </summary>
    /// <param name="defaultBranch">
    /// Task 12bb31f2: origin's default branch when the folder there is a repo's main checkout or a fresh worktree at that
    /// branch (the session began from a main checkout), so the message says to start from it in a worktree of its own.
    /// </param>
    /// <param name="how">
    /// How the move came about, after "moved this session from X to Y": "(Restart on)" for his click or a session's own
    /// `task restart`, BusyMove.How for a session moved off a busy machine (Deskbar task 06a12c6c).
    /// </param>
    public static string ResumeMessage(Guid taskId, string from, string to, Maybe<string> defaultBranch = default, CarriedWork? carried = null,
        string how = "(Restart on)") =>
        carried is not null ? CarriedMessage(taskId, from, to, carried, how) :
        $"Deskbar moved this session from {from} to {to} {how}. Its folder here is a different checkout: your work " +
        $"reached it only through origin. Run git fetch and bring your branch up to date (git status, git pull --ff-only, or " +
        $"check out the branch you pushed) before you go on, then carry on with the task." +
        defaultBranch.Match(
            branch => $" This folder starts from origin/{branch}, not from the worktree you worked in on {from}: make a worktree of " +
                      $"your own from origin/{branch}, or from the branch you pushed, before you change anything.",
            () => "") +
        $"\n{SessionKeeper.TaskLine(taskId)}";

    /// <summary>
    /// The resume message with the words that still waited unread for the session on the machine it left (HostedActDone.
    /// Unread, Deskbar-reports #140), put before its closing task line; the message as it is when there were none.
    /// </summary>
    public static string ResumeWithUnread(string message, Guid taskId, string from, Maybe<string> unread) =>
        unread.Where(text => text.Trim().Length > 0).Match(
            text => UntilTaskLine(message, taskId) +
                    $"\n\nThese messages reached you on {from} before the move, and you had not read them yet. Read them now and " +
                    $"answer them here:\n\n{text.Trim()}\n{SessionKeeper.TaskLine(taskId)}",
            () => message);

    /// <summary>A resume message with one more paragraph before its closing task line (BusyMove.GoBackLine), or as it is with none.</summary>
    public static string ResumeWithLine(string message, Guid taskId, Maybe<string> line) =>
        line.Match(text => UntilTaskLine(message, taskId) + $"\n\n{text}\n{SessionKeeper.TaskLine(taskId)}", () => message);

    /// <summary>How much of the unread words a leave sends back (HostedActDone.Unread): far under the link's frame, and
    /// more than any comment thread a session leaves unread.</summary>
    public const int UnreadLimit = 64 * 1024;

    /// <summary>The unread words cut at UnreadLimit, saying so when they were.</summary>
    public static string CutUnread(string text) =>
        text.Length <= UnreadLimit ? text : text[..UnreadLimit] + "\n\n(Cut here: the rest is still in the session's inbox on the machine it left.)";

    // The message without its closing task line, which ResumeWithUnread puts back last: the prompt hook reads the line that
    // every resume message ends with (SessionKeeper.TaskLine).
    static string UntilTaskLine(string message, Guid taskId) =>
        message.TrimEnd() is var trimmed && trimmed.EndsWith(SessionKeeper.TaskLine(taskId), StringComparison.Ordinal)
            ? trimmed[..^SessionKeeper.TaskLine(taskId).Length].TrimEnd()
            : trimmed;

    /// <summary>
    /// The message a session whose work came with it wakes to (Deskbar task 203b7362): its commits and changes are in this
    /// folder already, so it carries on; a branch it was on that this folder could not take, and untracked files that stayed,
    /// are said.
    /// </summary>
    public static string CarriedMessage(Guid taskId, string from, string to, CarriedWork carried, string how = "(Restart on)") =>
        $"Deskbar moved this session from {from} to {to} {how}, and its work came with it: {carried.Summary}. This folder " +
        $"is a different checkout, now at the commit you left (HEAD {carried.Head[..Math.Min(8, carried.Head.Length)]}" +
        (carried.Branch is { } branch ? $", branch {branch} on {from}; if git status shows HEAD detached, make that branch again with git switch -c" : "") +
        $") with your uncommitted changes in place. Check with git status and git log, then carry on with the task." +
        (carried.LeftBehind.Count > 0 ? $" {carried.Stayed} They are still in the folder on {from}." : "") +
        $"\n{SessionKeeper.TaskLine(taskId)}";

    /// <summary>
    /// The arguments of the resume on a server: a background resume with the message, and the options a task session starts
    /// with (model, the 400K window, the settings layer with Remote Control off and the model signature, the bypass mode in the cycle), since the server has no saved options
    /// for the session's job (ClaudeStart.AutoCompact explains them). Flags on a resume may bring the session up under a new
    /// id; the server's rows name whatever id it got, and that one joins the task. <paramref name="model"/> is the one the
    /// session last ran on (FirstResume.ModelOf), so the move neither changes it nor loses the cache kept for it.
    /// </summary>
    public static IReadOnlyList<string> ResumeArguments(string sessionId, string message, string model) =>
        FirstResume.WithOptions(["--bg", "--resume", sessionId, message], model);

    /// <summary>
    /// The resume a server runs instead of <paramref name="arguments"/> when Claude Code here already has a background job of
    /// that session (Deskbar task e88e67d0): <c>--bg --resume &lt;id&gt; &lt;message&gt;</c> with no flags. Measured on IT-PC094 on
    /// 2026-12-13: a session that had run there before (its jobs\&lt;short id&gt; folder was still there) came back from the
    /// flagged resume as a fork under a new id (77c3fc82 became 394d1998), while one the server had never run kept its id.
    /// A bare resume of a known job keeps its id and its saved options (ClaudeStart's notes on resumes). None when the
    /// arguments do not end in <c>--resume &lt;id&gt; &lt;message&gt;</c>, so anything else runs as the client sent it.
    /// </summary>
    public static Maybe<IReadOnlyList<string>> KnownJobResume(IReadOnlyList<string> arguments) =>
        arguments is [.., "--resume", var id, var message] && id.Length > 0
            ? Maybe.From<IReadOnlyList<string>>(["--bg", "--resume", id, message])
            : Maybe<IReadOnlyList<string>>.None;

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
    /// Where the server stages a moved session's packed work until its start (Deskbar task 203b7362, TranscriptPut.Work),
    /// and where it keeps the work it packed when a session left (WorkWant serves it): one file each per session id.
    /// </summary>
    public static string StagedWorkPath(string movesFolder, string sessionId) => Path.Combine(movesFolder, sessionId + ".work-in.zip");

    public static string PackedWorkPath(string movesFolder, string sessionId) => Path.Combine(movesFolder, sessionId + ".work-out.zip");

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
        var path = put.Work ? StagedWorkPath(movesFolder, put.SessionId) : StagedPath(movesFolder, put.SessionId);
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
