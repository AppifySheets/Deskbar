using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE TEAM INTAKE SETTING'S ONE SHAPE (part 2 of the PR comment watch, docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md,
// "team intake"; AppState.TeamIntakeRepos). Manage's multi-line box and the pipe's `intake add|remove` both come through
// here, so the stored list is always tidy whichever door it came in by: each line trimmed, blank lines dropped, the same
// repository typed twice in two cases kept once (the first spelling wins: GitHub treats the two as one repository), and a
// line that is not "owner/repo" refused by name rather than silently dropped, because a silently dropped line is an intake
// the user thinks they have and do not. ClaudeInbox.Sources skips a malformed entry too, which only an edited state.json
// can hold.
public static class TeamIntake
{
    // GitHub's own rules, loosely: an owner is letters, digits and hyphens; a repository also takes dots and underscores.
    // "." and ".." are not repositories (checked below), whatever the pattern allows.
    static readonly Regex Shape = new(@"^[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9._-]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>One "owner/repo", trimmed, or why it is not one.</summary>
    public static Result<string> Repo(string text) =>
        text.Trim() is var repo && Shape.IsMatch(repo) && repo.Split('/')[1] is not ("." or "..")
            ? repo
            : Result.Failure<string>($"\"{text.Trim()}\" is not a repository as owner/repo, for example gepha-geo/ecom-briefs.");

    /// <summary>
    /// The setting from what was typed or stored: trimmed, blanks dropped, duplicates (any case) kept once in first place;
    /// a failure naming every line that is not "owner/repo".
    /// </summary>
    public static Result<IReadOnlyList<string>> Normalised(IEnumerable<string> lines) =>
        lines.Where(line => !string.IsNullOrWhiteSpace(line)).Select(Repo).ToArray() is var repos
        && repos.Where(r => r.IsFailure).Select(r => r.Error).ToArray() is { Length: > 0 } errors
            ? Result.Failure<IReadOnlyList<string>>(string.Join(" ", errors))
            : repos.Select(r => r.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Whether two settings are the same list, spelling included (so a case fix is saved).</summary>
    public static bool SameAs(IReadOnlyList<string> a, IReadOnlyList<string> b) => a.SequenceEqual(b, StringComparer.Ordinal);
}
