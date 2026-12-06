using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// READING GIT'S OUTPUT FOR THE WORKTREE SWEEP (Deskbar task f3a15645, 2026-12-05). Design:
// docs/superpowers/specs/2026-12-05-done-task-cleanup-design.md.
//
// WHY A SEPARATE PURE CLASS. The sweep runs git (Windows project, GitCli) and judges the answers (WorktreeSweep). The
// text of the answers is the part that goes wrong quietly, so it is parsed here, with literal git output in the tests,
// and no process is started.

/// <summary>One entry of `git worktree list --porcelain`: its path, branch (None when detached), HEAD commit and whether git marks it locked.</summary>
public sealed record GitWorktree(string Path, Maybe<string> Branch, string Head, bool Locked);

public static class GitOutput
{
    // Paths a tool writes into a worktree by itself. They never count as work worth keeping (spec, rule 3). A folder
    // ends in a slash and matches by prefix; the others match exactly.
    // `.claude/settings.local.json` is Claude Code's own per-folder file: the permissions someone allowed while a session
    // worked in this worktree. The first dry run on the user's machine (2026-12-06) kept 156 of 272 worktrees for that
    // file alone. It holds no work, and the repo's main checkout keeps its own copy, so it goes with the worktree.
    static readonly string[] MachineWritten =
        [".claude-flow/", ".claude/proven-config.json", ".claude/.proven-config-version", ".claude/settings.local.json", ".serena/", ".playwright-mcp/"];

    // IGNORED FILES THAT CAN BE REGENERATED (review finding 10 of the worktree sweep). A path with one of these folder names
    // among its segments is build output or a tool's cache, and so are the machine-written .claude files below. Any other
    // ignored path (a `.env`, an app's own local config, a database) may be the only copy of something that matters, and
    // `git worktree remove --force` deletes ignored files too. Compared case-insensitively, segment by segment, so
    // `src/Foo/bin/` and `BIN/` both match but `binary.txt` does not.
    static readonly string[] RegenerableSegments =
        ["bin", "obj", "node_modules", ".vs", "TestResults", "packages", "artifacts", "dist", ".serena", ".claude-flow", ".playwright-mcp"];

    static readonly string[] RegenerableFiles =
        [".claude/proven-config.json", ".claude/.proven-config-version", ".claude/settings.local.json"];

    // WPF's markup compiler writes a throwaway `<Project>_<random>_wpftmp.csproj` next to the real project during a build
    // and sometimes leaves it behind when the build is stopped. Build output, matched by its file name ending.
    const string WpfTempProjectEnding = "_wpftmp.csproj";

    static IEnumerable<string> LinesOf(string text) =>
        text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0);

    /// <summary>
    /// Parses `git worktree list --porcelain`: blocks of `worktree &lt;path&gt;`, `HEAD &lt;sha&gt;`, then `branch refs/heads/x`
    /// or `detached`, and optionally `locked` (with or without a reason), separated by blank lines.
    /// </summary>
    public static IReadOnlyList<GitWorktree> Worktrees(string porcelain) =>
        porcelain.Replace("\r", "").Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(block => block.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            .Where(lines => lines.Any(l => l.StartsWith("worktree ")))
            .Select(lines => new GitWorktree(
                lines.First(l => l.StartsWith("worktree "))["worktree ".Length..],
                lines.FirstOrDefault(l => l.StartsWith("branch refs/heads/")) is { } branch
                    ? Maybe<string>.From(branch["branch refs/heads/".Length..])
                    : Maybe<string>.None,
                lines.FirstOrDefault(l => l.StartsWith("HEAD ")) is { } head ? head["HEAD ".Length..] : "",
                lines.Any(l => l == "locked" || l.StartsWith("locked "))))
            .ToArray();

    // The path of one `git status --porcelain=v1` line: two status letters, a space, then the path; a rename or copy
    // reads `old -> new` and the new path is what exists now. Git quotes a path with odd characters; the quotes go.
    static string PathOf(string line) =>
        line.Length > 3
            ? (line[3..] is var rest && rest.Contains(" -> ") ? rest[(rest.LastIndexOf(" -> ") + 4)..] : rest).Trim('"')
            : "";

    /// <summary>
    /// The paths of `git status --porcelain=v1 -uall` that are real changes: the machine-written ones are dropped.
    /// Untracked files count (`?? src/New.cs` is work nobody committed), except an empty one when
    /// <paramref name="isEmptyFile"/> says so.
    /// </summary>
    /// <remarks>
    /// EMPTY UNTRACKED FILES. A shell redirect gone wrong (`grep x > From`, a hook rewriting `>`) leaves zero-byte files
    /// named `From`, `$L` or `547)` at a worktree's root; the first dry run found them in a dozen worktrees. A file with
    /// no bytes holds no work, so it does not keep the worktree. Only untracked (`??`) entries: a tracked file emptied is
    /// a real change. The caller passes the check (relative path in, true when the file exists and is empty), so this
    /// stays free of disk access; without it every untracked file counts, as before.
    /// </remarks>
    public static IReadOnlyList<string> RealChanges(string statusPorcelain, Func<string, bool>? isEmptyFile = null) =>
        LinesOf(statusPorcelain)
            .Where(l => !(isEmptyFile is not null && l.StartsWith("?? ", StringComparison.Ordinal) && isEmptyFile(PathOf(l))))
            .Select(PathOf)
            .Where(p => p.Length > 0)
            .Where(p => !MachineWritten.Any(m => m.EndsWith('/') ? p.StartsWith(m, StringComparison.Ordinal) : p == m))
            .ToArray();

    /// <summary>
    /// The ignored entries (`!! path`) of `git status --ignored --porcelain=v1` that may matter: every one that is not
    /// regenerable build output or a tool's cache. Empty means the worktree holds nothing ignored worth keeping. Lines
    /// that are not `!!` (modified, untracked) are not this method's business.
    /// </summary>
    public static IReadOnlyList<string> IgnoredThatMatter(string statusIgnoredPorcelain) =>
        LinesOf(statusIgnoredPorcelain)
            .Where(l => l.StartsWith("!! ", StringComparison.Ordinal))
            .Select(PathOf)
            .Where(p => p.Length > 0)
            .Where(p => !IsRegenerable(p))
            .ToArray();

    static bool IsRegenerable(string path) =>
        RegenerableFiles.Contains(path, StringComparer.OrdinalIgnoreCase)
        || path.EndsWith(WpfTempProjectEnding, StringComparison.OrdinalIgnoreCase)
        || path.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => RegenerableSegments.Contains(segment, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Whether `git branch -D` must never touch this branch: the repo's default branch, and `main` or `master` whatever
    /// origin/HEAD says (review finding 4: a worktree checked out on the default branch is removed, its branch is not).
    /// </summary>
    public static bool IsProtectedBranch(string branch, string defaultBranch) =>
        new[] { defaultBranch, "main", "master" }.Contains(branch, StringComparer.OrdinalIgnoreCase);

    /// <summary>`git cherry origin/main HEAD` marks a commit missing upstream with `+`; no such line means all of it is on main (an empty answer too).</summary>
    public static bool CherryClean(string cherry) =>
        !LinesOf(cherry).Any(l => l.StartsWith('+'));

    /// <summary>The default branch from `git symbolic-ref refs/remotes/origin/HEAD` (`refs/remotes/origin/main` gives `main`), None when it is not that shape.</summary>
    public static Maybe<string> DefaultBranch(string symbolicRef) =>
        symbolicRef.Trim() is var text && text.StartsWith("refs/remotes/origin/") && text.Length > "refs/remotes/origin/".Length
            ? Maybe<string>.From(text["refs/remotes/origin/".Length..])
            : Maybe<string>.None;
}
