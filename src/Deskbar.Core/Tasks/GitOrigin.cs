using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE REPOSITORY A FOLDER IS A CHECKOUT OF (Deskbar task bfa53bb3, the "Folder fix"). A workspace's Folder is the user
// saying where that workspace's work lives, so a pull request in the repository checked out there belongs to that
// workspace, whatever older, misfiled tasks say (MisfiledTasks.Home). Pull requests name a repository as owner/repo on
// GitHub and a Folder is a path, so the bridge is the checkout's `origin` remote, read from its git config file.
//
// Reading the file, not running git: the sweep runs every half minute on the UI thread, and a process start per
// workspace there would cost far more than this. The file is read every sweep rather than cached, because a folder that
// is not a checkout yet can become one (traps: never cache a lookup failure that can succeed later); only a handful of
// workspaces have a Folder at all.
public static class GitOrigin
{
    // `url = https://github.com/owner/repo(.git)`, `git@github.com:owner/repo(.git)` or `ssh://git@github.com/owner/repo`.
    static readonly Regex GitHubUrl = new(@"github\.com[:/](?<owner>[A-Za-z0-9_.-]+)/(?<repo>[A-Za-z0-9_.-]+?)(?:\.git)?/?$",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// The "owner/repo" (lower case) of the <c>origin</c> remote in a git config file's text, or none when it has no
    /// origin or the origin is not on GitHub.
    /// </summary>
    public static Maybe<string> RepoOf(string configText) =>
        configText.Split('\n')
            .Select(raw => raw.Trim())
            // Each line paired with the section it sits in: a "[...]" line opens the next one.
            .Aggregate((Section: "", Urls: Array.Empty<string>()), (seen, line) =>
                line.StartsWith('[') ? (line, seen.Urls)
                : OriginSection.IsMatch(seen.Section) && line.Split('=', 2) is [var key, var value] && key.Trim().Equals("url", StringComparison.OrdinalIgnoreCase)
                    ? (seen.Section, seen.Urls.Append(value.Trim()).ToArray())
                    : seen)
            .Urls
            .Select(RepoOfUrl)
            .Where(repo => repo.HasValue)
            .Select(repo => repo.Value)
            .TryFirst();

    /// <summary>
    /// The "owner/repo" (lower case) of one remote URL in any of the forms above, or none when it is not on GitHub. Also
    /// what a hosted start's origin is read with (remote sessions step 3), so the two PCs agree on what a repo is.
    /// </summary>
    public static Maybe<string> RepoOfUrl(string url) =>
        GitHubUrl.Match(url.Trim()) is { Success: true } match
            ? $"{match.Groups["owner"].Value}/{match.Groups["repo"].Value}".ToLowerInvariant()
            : Maybe<string>.None;

    static readonly Regex OriginSection = new("^\\[remote\\s+\"origin\"\\]$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The "owner/repo" of the checkout a folder sits in, or none. It walks up from the folder to the first one holding
    /// <c>.git</c>: a directory (a plain checkout) has its config inside; a file (a worktree or submodule) points at its
    /// git directory, whose config may sit two levels up for a worktree (…/.git/worktrees/name). Any read failure is none.
    /// </summary>
    public static Maybe<string> OfFolder(string folder)
    {
        try
        {
            for (var dir = new DirectoryInfo(folder); dir is not null; dir = dir.Parent)
            {
                var git = Path.Combine(dir.FullName, ".git");
                if (Directory.Exists(git)) return ConfigIn(git);
                if (File.Exists(git))
                {
                    var pointer = File.ReadAllText(git).Trim();
                    if (!pointer.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase)) return Maybe<string>.None;
                    var gitDir = Path.GetFullPath(Path.Combine(dir.FullName, pointer["gitdir:".Length..].Trim()));
                    return ConfigIn(gitDir).Or(() => Directory.GetParent(gitDir)?.Parent is { } common ? ConfigIn(common.FullName) : Maybe<string>.None);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // A folder on a drive that is gone, or one Windows will not let us read: no repository, as for any folder.
        }
        return Maybe<string>.None;
    }

    static Maybe<string> ConfigIn(string gitDir) =>
        Path.Combine(gitDir, "config") is var config && File.Exists(config) ? RepoOf(File.ReadAllText(config)) : Maybe<string>.None;
}
