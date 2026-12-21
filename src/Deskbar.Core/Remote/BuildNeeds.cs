using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// CAN THE OTHER MACHINE BUILD THIS REPOSITORY? (Deskbar-reports #173, Deskbar task 54570785, 2026-12-20). A wake waiting for
// a slot moved a session to IT-PC094 (BusyMove, Why.Slot) halfway through a .NET change, and every restore there failed with
// 401: the repository's NuGet.Config takes its private feed's credentials from %GITHUB_PACKAGES_USER% and
// %GITHUB_PACKAGES_TOKEN%, and that server has neither. Placement looks at room only (SessionPlacement), so it could not know.
//
// The repository says itself what it needs: NuGet expands %NAME% in <packageSourceCredentials> from the environment, so a
// name there that the target does not have is a restore that fails. That is what is read here (Of), and compared with the
// names the server lists in its Welcome (HostInfo.EnvironmentNames; names only, never a value).
//
// ONLY FOR AN AUTOMATIC MOVE. "Restart on" and a session's own `task restart` go where they were told: somebody chose that
// machine, and plenty of work needs no build. A new start is placed as before, for the same reason.
//
// A server that lists no names (its Deskbar predates them) counts as lacking what the repository needs: an automatic move
// must not guess, and the session only goes on waiting where it is. A repository that needs nothing moves as before.
public static partial class BuildNeeds
{
    /// <summary>
    /// The environment variables the repository's NuGet.Config files read credentials from, over every such file git tracks
    /// in the checkout <paramref name="folder"/> is in (one may sit beside the solution, not at the top). Empty when there are
    /// none, or when git or a file cannot be read: the move's own checks speak for a folder that is broken.
    /// </summary>
    public static async Task<IReadOnlyList<string>> Of(IGit git, string folder)
    {
        var top = await git.Run(folder, "rev-parse", "--show-toplevel");
        if (top.IsFailure) return [];
        // icase: NuGet.Config, nuget.config and NuGet.config are all in use. -z: names come unquoted, whatever is in them.
        var files = await git.Run(folder, "ls-files", "-z", "--full-name", "--", ":(top,icase,glob)**/nuget.config");
        if (files.IsFailure) return [];
        return files.Value.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(file => NamesIn(TextOf(Path.Combine(top.Value.Trim(), file))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The names in %NAME% placeholders under one NuGet.Config's packageSourceCredentials; none in text that is not XML.</summary>
    public static IReadOnlyList<string> NamesIn(string config)
    {
        try
        {
            return XDocument.Parse(config).Descendants("packageSourceCredentials")
                .SelectMany(credentials => credentials.Descendants("add"))
                .SelectMany(add => Placeholder().Matches(add.Attribute("value")?.Value ?? ""))
                .Select(match => match.Groups[1].Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (XmlException)
        {
            return [];
        }
    }

    /// <summary>
    /// Why the machine called <paramref name="machine"/> cannot build a repository that needs <paramref name="needs"/>, or none
    /// when it can. <paramref name="has"/>: the names of its environment variables, none when it does not say.
    /// </summary>
    public static Maybe<string> WhyNot(IReadOnlyList<string> needs, Maybe<IReadOnlyList<string>> has, string machine)
    {
        if (needs.Count == 0) return Maybe<string>.None;
        if (!has.TryGetValue(out var names))
            return $"its repository's packages need {string.Join(" and ", needs)}, and {machine} does not say whether it has them (its Deskbar is older).";
        var missing = needs.Except(names, StringComparer.OrdinalIgnoreCase).ToList();
        return missing.Count == 0
            ? Maybe<string>.None
            : $"{machine} cannot restore its repository's packages: it has no {string.Join(" and no ", missing)}.";
    }

    /// <summary>
    /// The names of this process's environment variables that hold something, which are what a session started from it
    /// inherits. One set with `setx` counts once Deskbar was restarted, as it does for those sessions.
    /// </summary>
    public static IReadOnlyList<string> NamesHere() =>
        Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Where(pair => pair.Value is string { Length: > 0 })
            .Select(pair => (string)pair.Key)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

    static string TextOf(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    [GeneratedRegex("%([^%]+)%")]
    private static partial Regex Placeholder();
}
