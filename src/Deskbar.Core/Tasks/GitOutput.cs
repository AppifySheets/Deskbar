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
    static readonly string[] MachineWritten =
        [".claude-flow/", ".claude/proven-config.json", ".claude/.proven-config-version", ".serena/", ".playwright-mcp/"];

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
    /// Untracked files count (`?? src/New.cs` is work nobody committed).
    /// </summary>
    public static IReadOnlyList<string> RealChanges(string statusPorcelain) =>
        LinesOf(statusPorcelain)
            .Select(PathOf)
            .Where(p => p.Length > 0)
            .Where(p => !MachineWritten.Any(m => m.EndsWith('/') ? p.StartsWith(m, StringComparison.Ordinal) : p == m))
            .ToArray();

    /// <summary>`git cherry origin/main HEAD` marks a commit missing upstream with `+`; no such line means all of it is on main (an empty answer too).</summary>
    public static bool CherryClean(string cherry) =>
        !LinesOf(cherry).Any(l => l.StartsWith('+'));

    /// <summary>The default branch from `git symbolic-ref refs/remotes/origin/HEAD` (`refs/remotes/origin/main` gives `main`), None when it is not that shape.</summary>
    public static Maybe<string> DefaultBranch(string symbolicRef) =>
        symbolicRef.Trim() is var text && text.StartsWith("refs/remotes/origin/") && text.Length > "refs/remotes/origin/".Length
            ? Maybe<string>.From(text["refs/remotes/origin/".Length..])
            : Maybe<string>.None;
}
