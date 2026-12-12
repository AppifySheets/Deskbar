using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// Where a task's session runs, this PC or the paired server (remote sessions step 3, plan
// docs/superpowers/plans/2026-12-10-remote-sessions-step3.md, PR C). Pure: the setting's key and words, the decision, and
// the folder a start sends to the server with the reasons one cannot go.
public enum SessionHost
{
    // The default for every repo with no setting.
    ThisPc,
    Server,
    // The server only while this PC's machine-busy hold holds (MachineLoad.Hold).
    ServerWhenBusy,
}

public static class SessionHosting
{
    // The words of `remote run-on <folder> here|server|busy` and of AppState.SessionHosts' values. Stored as words, not
    // as the enum: state.json writes enums by name, and an older build reading a name it does not know would fail the
    // whole file, where an unknown word here reads as this PC.
    public const string Here = "here";
    public const string ServerWord = "server";
    public const string Busy = "busy";

    public static Result<SessionHost> Parse(string word) => word.Trim().ToLowerInvariant() switch
    {
        Here => SessionHost.ThisPc,
        ServerWord => SessionHost.Server,
        Busy => SessionHost.ServerWhenBusy,
        _ => Result.Failure<SessionHost>($"Say where with here, server or busy, not {word}."),
    };

    public static string Word(SessionHost host) => host switch
    {
        SessionHost.Server => ServerWord,
        SessionHost.ServerWhenBusy => Busy,
        _ => Here,
    };

    // The setting's key for a folder: its repo's folder (a worktree finds its repo's setting, plan R9), forward slashes
    // turned into backslashes, lower case, so the key is the same however the path was typed. The slashes matter (report
    // Deskbar-reports#78, fault 2): `remote run-on E:/repos/freight server` stored "e:/repos/freight", a session's folder
    // is "E:\repos\freight", and every start of that repo silently stayed on this PC.
    public static string KeyOf(string folder) => MisfiledTasks.FolderKey(folder.Replace('/', '\\')).ToLowerInvariant();

    // The setting for a folder; this PC when there is none or its word is unknown. Stored keys go through KeyOf again, so a
    // setting written before KeyOf turned slashes (a key like "e:/repos/freight") is still found.
    public static SessionHost Of(IReadOnlyDictionary<string, string>? hosts, string folder) =>
        WordOf(hosts, folder).Bind(word => Parse(word) is { IsSuccess: true } host ? Maybe.From(host.Value) : Maybe<SessionHost>.None)
            .GetValueOrDefault(SessionHost.ThisPc);

    // The stored word for a folder's repo, matched on KeyOf of both sides.
    static Maybe<string> WordOf(IReadOnlyDictionary<string, string>? hosts, string folder)
    {
        var key = KeyOf(folder);
        return (hosts ?? new Dictionary<string, string>()).TryFirst(kv => KeyOf(kv.Key) == key).Map(kv => kv.Value);
    }

    // Why a start of this folder stays on this PC, for the trace (report Deskbar-reports#78, fault 3: a missed setting was
    // invisible). Names the key looked up and the keys set, so a key typed differently from the folder shows at once.
    public static string WhyHere(IReadOnlyDictionary<string, string>? hosts, string folder, bool busy) =>
        WordOf(hosts, folder) is { HasValue: true } word
            ? Parse(word.Value) is { IsSuccess: true } host
                ? host.Value == SessionHost.ServerWhenBusy && !busy
                    ? $"{KeyOf(folder)} runs on the server only while this PC is busy, and it is not"
                    : $"{KeyOf(folder)} is set to {Word(host.Value)}"
                : $"{KeyOf(folder)} is set to {word.Value}, a word this build does not know, read as here"
            : $"no run-on setting names {KeyOf(folder)} (set: {string.Join(", ", (hosts ?? new Dictionary<string, string>()).Keys)})";

    // Whether a start goes to the server: always for Server, while the machine is busy for ServerWhenBusy.
    public static bool ToServer(SessionHost host, bool busy) =>
        host == SessionHost.Server || (host == SessionHost.ServerWhenBusy && busy);

    // The facts about the start's folder, as git tells them. Origin is the origin URL (none: not a git repo, or no origin);
    // Upstream the current branch's upstream as `git rev-parse --abbrev-ref @{u}` prints it ("origin/feature"), none when it
    // has none; Dirty whether `git status --porcelain --untracked-files=no` printed anything (untracked files do not count,
    // server-first placement PR 3: a main checkout's scratch files kept every task of its repo on this PC, and the server
    // has no use for them); Ahead the commits not on the upstream.
    public sealed record FolderFacts(Maybe<string> Origin, Maybe<string> Upstream, bool Dirty, int Ahead);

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
