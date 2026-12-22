using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// Where a task's session runs (remote sessions step 3, plan docs/superpowers/plans/2026-12-10-remote-sessions-step3.md,
// PR C; reworded by server-first placement PR 3, docs/superpowers/specs/2026-12-12-server-first-placement-design.md,
// "Placement (PR 3)"). Pure: the setting's key and words, and the folder a start sends to a server with the reasons one
// cannot go. Which machine a start goes to is SessionPlacement's decision; this only reads the repo's word.
public static class SessionHosting
{
    // The words of `remote run-on <folder> <word>` and of AppState.SessionHosts' values. Stored as words, not as an enum:
    // state.json writes enums by name, and an older build reading a name it does not know would fail the whole file.
    //   auto    servers first, this PC as the overflow. The default for a repo with no setting, so it is never stored.
    //   here    always this PC, under its own gates (Deskbar's own repo, whose live tests need this desktop).
    //   server  any server, never this PC: waits while none has room.
    //   busy    an older word ("the server while this PC is busy"); read and stored as auto.
    //   any other single word is a machine name or a server label: that server only, never this PC.
    public const string Auto = "auto";
    public const string Here = "here";
    public const string ServerWord = "server";
    public const string Busy = "busy";

    /// <summary>
    /// The word as it is stored: the four keywords in lower case (busy as auto), a machine name or label as typed. Refused:
    /// an empty word, or one with a space or a character no machine name has, so a typo of a path or a sentence is caught.
    /// </summary>
    public static Result<string> Parse(string word)
    {
        var trimmed = word.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            Auto or Busy => Auto,
            Here => Here,
            ServerWord => ServerWord,
            _ when IsName(trimmed) => trimmed,
            _ => Result.Failure<string>($"Say where with auto, here, server, or a server's machine name or label, not {word}."),
        };
    }

    /// <summary>Whether the word is a keyword rather than a machine name or label.</summary>
    public static bool IsKeyword(string word) => word.ToLowerInvariant() is Auto or Here or ServerWord or Busy;

    /// <summary>A machine name or label: letters, digits, dash, underscore and dot, nothing else.</summary>
    public static bool IsName(string word) =>
        word.Length > 0 && word.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.');

    // The setting's key for a folder: its repo's folder (a worktree finds its repo's setting, plan R9), forward slashes
    // turned into backslashes, lower case, so the key is the same however the path was typed. The slashes matter (report
    // Deskbar-reports#78, fault 2): `remote run-on E:/repos/freight server` stored "e:/repos/freight", a session's folder
    // is "E:\repos\freight", and every start of that repo silently stayed on this PC.
    public static string KeyOf(string folder) => MisfiledTasks.FolderKey(folder.Replace('/', '\\')).ToLowerInvariant();

    /// <summary>
    /// The word for a folder's repo: the stored one, or auto when there is none. Stored keys go through KeyOf again, so a
    /// setting written before KeyOf turned slashes (a key like "e:/repos/freight") is still found. An unknown stored word
    /// comes back as it is; SessionPlacement.WantedFor decides what it means (a server's name, or this PC for safety).
    /// </summary>
    public static string Of(IReadOnlyDictionary<string, string>? hosts, string folder) => WordOf(hosts, folder).GetValueOrDefault(Auto);

    // The stored word for a folder's repo, matched on KeyOf of both sides.
    public static Maybe<string> WordOf(IReadOnlyDictionary<string, string>? hosts, string folder)
    {
        var key = KeyOf(folder);
        return (hosts ?? new Dictionary<string, string>()).TryFirst(kv => KeyOf(kv.Key) == key).Map(kv => kv.Value);
    }

    /// <summary>
    /// The setting in words for the trace (report Deskbar-reports#78, fault 3: a missed setting was invisible). Names the key
    /// looked up, and with no setting the keys that are set, so a key typed differently from the folder shows at once.
    /// </summary>
    public static string Describe(IReadOnlyDictionary<string, string>? hosts, string folder) =>
        WordOf(hosts, folder).Match(
            word => $"{KeyOf(folder)} is set to {word}",
            () => $"no run-on setting names {KeyOf(folder)}, so it is auto (set: {string.Join(", ", (hosts ?? new Dictionary<string, string>()).Keys)})");

    // The facts about the start's folder, as git tells them. Origin is the origin URL (none: not a git repo, or no origin);
    // Upstream the current branch's upstream as `git rev-parse --abbrev-ref @{u}` prints it ("origin/feature"), none when it
    // has none; Dirty whether `git status --porcelain --untracked-files=no` printed anything (untracked files do not count,
    // server-first placement PR 3: a main checkout's scratch files kept every task of its repo on this PC, and the server
    // has no use for them); Ahead the commits not on the upstream.
    public sealed record FolderFacts(Maybe<string> Origin, Maybe<string> Upstream, bool Dirty, int Ahead)
    {
        // A FRESH START FROM A MAIN CHECKOUT (task 12bb31f2, measured on v2.6.219: none of 11 fresh starts went to the paired
        // server). MainCheckout: the folder is a repo's main checkout, not a linked worktree (`git rev-parse --git-dir` is
        // the same folder as `--git-common-dir`). DefaultBranch: origin's default branch as a bare name ("main"), filled in
        // only by WithDefaultBranch, none when git could not say. Init properties, so the positional facts stay as they
        // were for every caller that does not care.
        public bool MainCheckout { get; init; }
        public Maybe<string> DefaultBranch { get; init; }
    }

    /// <summary>
    /// The folder's facts as git tells them, each read on its own; a failure reads as "none" and the caller's rule says what
    /// is missing. Shared by a start for a server (HostedStarts) and a session's move (SessionMove.NotPushed), on either PC.
    /// Origin's default branch is not read here (review of PR 1209, finding 4): only the callers that use it ask for it,
    /// through WithDefaultBranch, since its last fallback asks origin over the network.
    /// </summary>
    public static async Task<FolderFacts> ReadFacts(IGit git, string folder)
    {
        var origin = await git.Run(folder, "remote", "get-url", "origin").ConfigureAwait(false);
        var upstream = await git.Run(folder, "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}").ConfigureAwait(false);
        // Tracked files only (server-first placement PR 3): untracked scratch files in a main checkout kept every task of its
        // repo on this PC, and the server's clone has no use for them anyway.
        var status = await git.Run(folder, "status", "--porcelain", "--untracked-files=no").ConfigureAwait(false);
        // Deskbar task 203b7362: a folder whose files differ only by line endings is clean (WorkCarry.Changed), here as in
        // a move's own check (SessionMove.ReadWork), or a start from it was refused for changes nobody made.
        if (status.IsSuccess && status.Value.Trim().Length > 0 && await WorkCarry.Changed(git, folder).ConfigureAwait(false) is { IsSuccess: true, Value.Count: 0 })
            status = Result.Success("");
        var ahead = upstream.IsSuccess ? await git.Run(folder, "rev-list", "--count", "@{u}..HEAD").ConfigureAwait(false) : Result.Success("0");
        // Main checkout or linked worktree: both directories in one call, as absolute paths so the two compare as text.
        var dirs = await git.Run(folder, "rev-parse", "--path-format=absolute", "--git-dir", "--git-common-dir").ConfigureAwait(false);
        return new FolderFacts(
            origin.IsSuccess && origin.Value.Trim().Length > 0 ? origin.Value.Trim() : Maybe<string>.None,
            upstream.IsSuccess && upstream.Value.Trim().Length > 0 ? upstream.Value.Trim() : Maybe<string>.None,
            status.IsFailure || status.Value.Trim().Length > 0,
            ahead.IsSuccess && int.TryParse(ahead.Value.Trim(), out var n) ? n : 0)
        {
            MainCheckout = dirs.IsSuccess && IsMainCheckout(dirs.Value),
        };
    }

    /// <summary>
    /// The facts with origin's default branch filled in, for a main checkout with a GitHub origin (review of PR 1209,
    /// finding 4: the origin is checked first, so no other remote is ever asked). Unchanged for anything else, so a linked
    /// worktree never reads it. StartFolder needs it for every main checkout, the clean one on the default branch included
    /// (task fbaadca1); it is usually a local read (DefaultBranchOf), the network only when origin/HEAD, origin/main and
    /// origin/master are all missing.
    /// </summary>
    public static async Task<FolderFacts> WithDefaultBranch(IGit git, string folder, FolderFacts facts) =>
        facts.MainCheckout && OriginRefusal(folder, facts).HasNoValue
            ? facts with { DefaultBranch = await DefaultBranchOf(git, folder).ConfigureAwait(false) }
            : facts;

    // How long origin may take to say its default branch: the start waits on it, and a server that cannot be reached in this
    // long would not take the start anyway.
    static readonly TimeSpan LsRemoteTimeout = TimeSpan.FromSeconds(10);

    // ORIGIN'S DEFAULT BRANCH, cheapest first (review of PR 1209, finding 4):
    //   1. `git symbolic-ref refs/remotes/origin/HEAD`, set by `git clone`, when the branch it names still exists locally;
    //   2. origin/main, then origin/master, when they exist locally (a clone whose origin/HEAD was never set, such as one
    //      made with `git init` and `remote add`, which is how this repo's own main checkout is: measured 2026-12-13);
    //   3. `git ls-remote --symref origin HEAD`, which asks origin, within LsRemoteTimeout. Its answer is then stored with
    //      `git remote set-head origin <branch>`, so the next start finds it at step 1 without the network.
    // Also RemovedWorktree's, for the folder it makes again.
    internal static async Task<Maybe<string>> DefaultBranchOf(IGit git, string folder)
    {
        var local = await git.Run(folder, "symbolic-ref", "refs/remotes/origin/HEAD").ConfigureAwait(false);
        // Only while the branch it names is still there (Deskbar task 527bea21). `git symbolic-ref` prints origin/HEAD's
        // target even when that ref is gone (measured: exit 0 for a dangling target), and a repo whose default branch
        // was renamed on GitHub (master to main) keeps a clone's origin/HEAD at origin/master forever, as `fetch --prune`
        // drops origin/master but never moves origin/HEAD. The server was then sent "master" and refused the start
        // ("origin has no branch master"). A dangling answer falls through to the steps below, and step 3 stores the
        // right one.
        if (local.IsSuccess && DefaultBranchFromSymbolicRef(local.Value) is { HasValue: true } known
            && (await git.Run(folder, "rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{known.Value}").ConfigureAwait(false)).IsSuccess)
            return known;
        foreach (var guess in new[] { "main", "master" })
            if ((await git.Run(folder, "rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{guess}").ConfigureAwait(false)).IsSuccess)
                return guess;
        var remote = await git.Run(folder, LsRemoteTimeout, "ls-remote", "--symref", "origin", "HEAD").ConfigureAwait(false);
        var told = remote.IsSuccess ? DefaultBranchFromLsRemote(remote.Value) : Maybe<string>.None;
        // Remembered for next time; a failure only means the next start asks origin again.
        if (told.HasValue) await git.Run(folder, "remote", "set-head", "origin", told.Value).ConfigureAwait(false);
        return told;
    }

    /// <summary>
    /// Whether `git rev-parse --path-format=absolute --git-dir --git-common-dir` printed the same folder twice: a main
    /// checkout. A linked worktree's git dir is &lt;common&gt;/worktrees/&lt;name&gt;. Compared ignoring case and the
    /// slash's direction, as git for Windows prints forward slashes and the drive letter in either case.
    /// </summary>
    public static bool IsMainCheckout(string revParseOutput)
    {
        var lines = revParseOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 2 && Normal(lines[0]) == Normal(lines[1]);

        static string Normal(string path) => path.Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
    }

    /// <summary>"refs/remotes/origin/main" (what `git symbolic-ref refs/remotes/origin/HEAD` prints) is "main".</summary>
    public static Maybe<string> DefaultBranchFromSymbolicRef(string output)
    {
        const string prefix = "refs/remotes/origin/";
        var line = output.Trim();
        return line.StartsWith(prefix, StringComparison.Ordinal) && line.Length > prefix.Length ? line[prefix.Length..] : Maybe<string>.None;
    }

    /// <summary>
    /// The branch in `git ls-remote --symref origin HEAD`'s first line, "ref: refs/heads/main&lt;TAB&gt;HEAD", is "main".
    /// </summary>
    public static Maybe<string> DefaultBranchFromLsRemote(string output)
    {
        const string prefix = "ref: refs/heads/";
        return output.Split('\n', StringSplitOptions.TrimEntries)
            .TryFirst(line => line.StartsWith(prefix, StringComparison.Ordinal))
            .Map(line => line[prefix.Length..].Split('\t', ' ')[0])
            .Where(branch => branch.Length > 0);
    }

    // THE FOLDER A FRESH TASK START SENDS (HostedStarts; task 12bb31f2). On a machine where every session makes its own
    // worktree, a main checkout sits detached, on a stale local branch with no upstream, or with stray files, and Folder
    // refused every start made from it (none of 11 starts measured on v2.6.219 reached the server). Its branch and changes
    // are not the task's work, so:
    //   - a linked worktree is a task's own work and keeps every check (Folder);
    //   - a main checkout that Folder takes (clean, nothing unpushed, on a branch with an origin upstream) starts on that
    //     branch as before (review of PR 1209, finding 5): someone who checked a branch out there meant it;
    //   - except when that branch IS origin's default branch (task fbaadca1): it goes fresh too. Sent as plain "main", the
    //     server puts it in the one shared remote-main worktree of its clone, which takes a single session at a time, so
    //     with one gepha task already running there a restart of another one from the same clean main checkout was refused
    //     ("remote-main is in use by another hosted session", measured 2026-12-13 on 2.6.229) and waited forever, pinned
    //     to that server. Fresh starts the same commit (origin's copy of the default branch) in a worktree of the task's
    //     own, so nothing is lost, and the session makes its own branch to push instead of committing onto main;
    //   - any other main checkout goes on origin's DEFAULT branch with Fresh set (FreshFolder): the server starts it in a
    //     detached worktree of the task's own, and none of the dirty, upstream or ahead checks apply.
    // The GitHub origin is required either way. The caller fills DefaultBranch in first (WithDefaultBranch, which leaves a
    // linked worktree's facts alone). With the default branch unknown, a main checkout Folder takes keeps its branch.
    public static Result<HostedFolder> StartFolder(string folder, string? reposFolder, FolderFacts facts)
    {
        var plain = Folder(folder, reposFolder, facts);
        if (!facts.MainCheckout || OriginRefusal(folder, facts).HasValue) return plain;
        return plain.IsSuccess && !OnDefaultBranch(plain.Value, facts) ? plain : FreshFolder(folder, reposFolder, facts);
    }

    // Whether the folder Folder made stands on origin's default branch, as far as the facts know it (none: not known).
    static bool OnDefaultBranch(HostedFolder hosted, FolderFacts facts) =>
        facts.DefaultBranch.TryGetValue(out var defaultBranch) && string.Equals(hosted.Branch, defaultBranch, StringComparison.Ordinal);

    /// <summary>
    /// A main checkout sent fresh, on origin's default branch (StartFolder, and a restart of a session that began fresh,
    /// SessionMover): only the GitHub origin and a known default branch are required.
    /// </summary>
    public static Result<HostedFolder> FreshFolder(string folder, string? reposFolder, FolderFacts facts)
    {
        if (OriginRefusal(folder, facts) is { HasValue: true } refused) return Result.Failure<HostedFolder>(refused.Value);
        if (facts.DefaultBranch.HasNoValue)
            return Result.Failure<HostedFolder>($"{folder} is a main checkout and git could not say origin's default branch, which a start on the other PC begins from.");
        return new HostedFolder(RelativeTo(reposFolder, ClaudeStart.RepoOf(folder).TrimEnd('\\', '/')), facts.Origin.Value, facts.DefaultBranch.Value)
        {
            Fresh = true,
        };
    }

    // A TASK'S BRANCH THAT WAS NEVER PUSHED (Deskbar-reports #88). Every fresh task worktree sits on a new local branch with
    // no upstream, and Folder refuses that ("is on a branch with no upstream; push it first"), so a session could not move to
    // a server until someone pushed its branch by hand, even with nothing of its own on it. Such a branch is pushed to origin
    // under its own name with its upstream set, and the facts are read again, when ALL of these hold:
    //   - the folder is a Claude Code worktree (<repo>\.claude\worktrees\<name>, WorktreeOwnership.IsWorktree), so a
    //     person's own `git worktree add` folder never gets a branch on the shared origin without them (review of the fix);
    //   - it is clean, has a GitHub origin, and HEAD is on a branch (detached: nothing to push);
    //   - it has no upstream OF ITS OWN: none at all, or one under another name. The second is the usual shape here: a
    //     worktree made with `git worktree add -b <topic> ... origin/main` tracks origin/main (measured: three of four such
    //     worktrees in this repo, second review of the fix), and Folder would send it as branch "main", into the server's
    //     one shared remote-main worktree, behind any other session of the repo (the queueing task fbaadca1 fixed for main
    //     checkouts). An upstream of the same name (origin/<branch>) is its own, and so is a configured one whose branch
    //     on origin was merged and deleted (`branch.<name>.merge` naming itself): that one must not be brought back;
    //   - it is not main, master, nor origin's default branch as this clone knows it (origin/HEAD, read locally, never over
    //     the network: the move's answer waits on this);
    //   - origin has no branch of that name as this clone knows it (pushing would move it, or fail);
    //   - it holds no commit that no branch on origin has: that is work the person has not pushed (SessionMove.NotPushed).
    // So the push adds only a branch NAME to origin: every commit is already there. Anything else is left for Folder to judge
    // as before; a main checkout never comes here (StartFolder sends it fresh). A push that fails is the refusal, with git's
    // message.
    /// <summary>
    /// The folder's facts once a never-pushed task branch is pushed (see the comment above); the facts as they were when the
    /// folder is not such a branch. A failure carries git's reason for a push that did not go.
    /// </summary>
    public static async Task<Result<FolderFacts>> Published(IGit git, string folder, FolderFacts facts, Action<string>? trace = null)
    {
        if (!Tasks.WorktreeOwnership.IsWorktree(folder) || facts.MainCheckout || facts.Dirty || OriginRefusal(folder, facts).HasValue) return facts;
        // The full ref, not --short, which prints "heads/x" when a tag shares the name (review of the fix).
        const string heads = "refs/heads/";
        var head = await git.Run(folder, "symbolic-ref", "--quiet", "HEAD").ConfigureAwait(false);
        if (head.IsFailure || head.Value.Trim() is not { } full || !full.StartsWith(heads, StringComparison.Ordinal) || full.Length == heads.Length)
            return facts;
        var branch = full[heads.Length..];
        if (branch is "main" or "master") return facts;
        if (facts.Upstream.Map(u => u == $"origin/{branch}").GetValueOrDefault(false)) return facts;
        var merge = await git.Run(folder, "config", "--get", $"branch.{branch}.merge").ConfigureAwait(false);
        if (merge.IsSuccess && merge.Value.Trim() == full) return facts;
        var originHead = await git.Run(folder, "symbolic-ref", "refs/remotes/origin/HEAD").ConfigureAwait(false);
        if (originHead.IsSuccess && DefaultBranchFromSymbolicRef(originHead.Value).Map(d => d == branch).GetValueOrDefault(false)) return facts;
        if ((await git.Run(folder, "rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{branch}").ConfigureAwait(false)).IsSuccess) return facts;
        var lacking = await git.Run(folder, "rev-list", "--count", "HEAD", "--not", "--remotes=origin").ConfigureAwait(false);
        if (lacking.IsFailure || !int.TryParse(lacking.Value.Trim(), out var count) || count > 0) return facts;
        var pushed = await git.Run(folder, "push", "--set-upstream", "origin", $"{full}:{full}").ConfigureAwait(false);
        trace?.Invoke($"session hosting: pushed {branch} from {folder} for a start on the server: {(pushed.IsSuccess ? "ok" : pushed.Error.Trim())}");
        if (pushed.IsFailure) return Result.Failure<FolderFacts>($"{folder} is on branch {branch}, which origin does not have, and pushing it failed: {pushed.Error.Trim()}");
        return await ReadFacts(git, folder).ConfigureAwait(false);
    }

    // The two refusals every hosted folder shares: no origin, or an origin that is not on GitHub.
    static Maybe<string> OriginRefusal(string folder, FolderFacts facts) =>
        facts.Origin.HasNoValue ? $"{folder} is not a git repo with an origin, so it cannot run on the other PC."
        : GitOrigin.RepoOfUrl(facts.Origin.Value).HasNoValue ? $"Only GitHub repos can run on the other PC for now, and {facts.Origin.Value} is not one."
        : Maybe<string>.None;

    // The folder as the server is told it, or why the start cannot go there (plan, R10). The server works in its own clone,
    // so anything that exists only on this PC would be missing there: uncommitted changes, commits not pushed, a branch
    // with no upstream. Every folder sends its branch, which the server checks out in a worktree of its own.
    public static Result<HostedFolder> Folder(string folder, string? reposFolder, FolderFacts facts)
    {
        if (OriginRefusal(folder, facts) is { HasValue: true } refused) return Result.Failure<HostedFolder>(refused.Value);
        if (facts.Dirty) return Result.Failure<HostedFolder>($"{folder} has uncommitted changes the other PC would not have.");
        // The main checkout as much as a worktree (review of PR C, finding 4): the server never starts in its clone's own
        // checkout, which may be behind origin or on another branch, but in a worktree at origin's copy of this branch.
        if (facts.Upstream.HasNoValue) return Result.Failure<HostedFolder>($"{folder} is on a branch with no upstream; push it first.");
        if (facts.Ahead > 0)
            return Result.Failure<HostedFolder>($"{folder} has {facts.Ahead} commit{(facts.Ahead == 1 ? "" : "s")} not pushed; push first.");
        return BranchOf(facts.Upstream.Value)
            .Map(branch => new HostedFolder(RelativeTo(reposFolder, ClaudeStart.RepoOf(folder).TrimEnd('\\', '/')), facts.Origin.Value, branch));
    }

    // "origin/feature/x" is branch "feature/x"; an upstream on another remote is not one the server's clone has.
    static Result<string?> BranchOf(string upstream) =>
        upstream.StartsWith("origin/", StringComparison.Ordinal) && upstream.Length > "origin/".Length
            ? upstream["origin/".Length..]
            : Result.Failure<string?>($"The branch's upstream {upstream} is not on origin, which is what the other PC clones.");

    // The repo's path under the repos folder, or null when it is not under it (the server then uses <root>\<owner>\<repo>).
    static string? RelativeTo(string? reposFolder, string repo)
    {
        if (string.IsNullOrWhiteSpace(reposFolder)) return null;
        var relative = Path.GetRelativePath(reposFolder, repo);
        return relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? null : relative;
    }
}
