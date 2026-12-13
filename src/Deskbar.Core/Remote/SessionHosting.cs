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
    public sealed record FolderFacts(Maybe<string> Origin, Maybe<string> Upstream, bool Dirty, int Ahead);

    /// <summary>
    /// The folder's facts as git tells them, each read on its own; a failure reads as "none" and the caller's rule says what
    /// is missing. Shared by a start for a server (HostedStarts) and a session's move (SessionMove.NotPushed), on either PC.
    /// </summary>
    public static async Task<FolderFacts> ReadFacts(IGit git, string folder)
    {
        var origin = await git.Run(folder, "remote", "get-url", "origin").ConfigureAwait(false);
        var upstream = await git.Run(folder, "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}").ConfigureAwait(false);
        // Tracked files only (server-first placement PR 3): untracked scratch files in a main checkout kept every task of its
        // repo on this PC, and the server's clone has no use for them anyway.
        var status = await git.Run(folder, "status", "--porcelain", "--untracked-files=no").ConfigureAwait(false);
        var ahead = upstream.IsSuccess ? await git.Run(folder, "rev-list", "--count", "@{u}..HEAD").ConfigureAwait(false) : Result.Success("0");
        return new FolderFacts(
            origin.IsSuccess && origin.Value.Trim().Length > 0 ? origin.Value.Trim() : Maybe<string>.None,
            upstream.IsSuccess && upstream.Value.Trim().Length > 0 ? upstream.Value.Trim() : Maybe<string>.None,
            status.IsFailure || status.Value.Trim().Length > 0,
            ahead.IsSuccess && int.TryParse(ahead.Value.Trim(), out var n) ? n : 0);
    }

    // The folder as the server is told it, or why the start cannot go there (plan, R10). The server works in its own clone,
    // so anything that exists only on this PC would be missing there: uncommitted changes, commits not pushed, a branch
    // with no upstream. Every folder sends its branch, which the server checks out in a worktree of its own.
    public static Result<HostedFolder> Folder(string folder, string? reposFolder, FolderFacts facts)
    {
        if (facts.Origin.HasNoValue) return Result.Failure<HostedFolder>($"{folder} is not a git repo with an origin, so it cannot run on the other PC.");
        if (GitOrigin.RepoOfUrl(facts.Origin.Value).HasNoValue)
            return Result.Failure<HostedFolder>($"Only GitHub repos can run on the other PC for now, and {facts.Origin.Value} is not one.");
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
