using System.IO;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Claude;

// WHICH OF THE TOOLS DESKBAR'S SESSIONS NEED ARE ON THIS MACHINE (Deskbar task eb28fb28; ToolSetup in Core says what each
// is for and how the missing ones are installed). Asked fresh on every call and never cached, for ClaudeLocator's reason:
// a tool installed while Deskbar runs (by the setup window itself, most often) has to count from the next look on, and
// "never cache a lookup failure that can succeed later" is one of this repository's traps. A look is a few dozen
// File.Exists calls.
public static class ToolLocator
{
    /// <summary>The tools of <see cref="ToolSetup.All"/> that cannot be found, in that order; empty when all are here.</summary>
    public static IReadOnlyList<SetupTool> Missing() =>
        ToolSetup.All.Where(tool => !Found(tool)).ToList();

    /// <summary>Whether the tool can be found where Deskbar looks for it.</summary>
    public static bool Found(SetupTool tool) => tool switch
    {
        SetupTool.Git => Git().HasValue,
        SetupTool.GitHubCli => GitHubCli.Find().HasValue,
        SetupTool.ClaudeCode => ClaudeLocator.Find().HasValue,
        _ => true,
    };

    /// <summary>
    /// The full path of git.exe: on Deskbar's own PATH, then the user's and the machine's as the registry holds them now,
    /// then the two folders Git for Windows' installer uses, the machine-wide one (%ProgramFiles%\Git\cmd) and the
    /// per-user one Deskbar's setup installs into (%LOCALAPPDATA%\Programs\Git\cmd). None when it is in none of them.
    /// </summary>
    public static Maybe<string> Git() =>
        SearchFolders()
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd"))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ToolSetup.GitFolder, "cmd"))
            .Select(folder => Path.Combine(folder, "git.exe"))
            .TryFirst(File.Exists);

    /// <summary>
    /// Git for Windows' bash.exe, for a command's Run button (Deskbar task 5b367f87, CommandRun): the bash.exe of the Git
    /// that git.exe belongs to, found by walking up from git.exe (it sits in cmd, bin or mingw64\bin), then the two folders
    /// Git for Windows installs in. Never the bash.exe on the PATH, which on most machines is WSL's in System32 and would
    /// run the command in Linux. None without Git for Windows.
    /// </summary>
    public static Maybe<string> GitBash() =>
        Git().Map(git => Ancestors(Path.GetDirectoryName(git)).Take(3)
                .SelectMany(folder => new[] { Path.Combine(folder, "bin", "bash.exe"), Path.Combine(folder, "bash.exe") }))
            .GetValueOrDefault([])
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe"))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ToolSetup.GitFolder, "bin", "bash.exe"))
            .Where(path => !path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase))
            .TryFirst(File.Exists);

    // A folder and the folders above it, nearest first.
    static IEnumerable<string> Ancestors(string? folder)
    {
        for (var at = folder; !string.IsNullOrEmpty(at); at = Path.GetDirectoryName(at)) yield return at;
    }

    /// <summary>
    /// The PowerShell a command's Run button drives its run with (CommandRun): PowerShell 7's pwsh.exe on the PATH or in
    /// its own install folder, else Windows PowerShell, which every Windows has.
    /// </summary>
    public static string PowerShell() =>
        SearchFolders()
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7"))
            .Select(folder => Path.Combine(folder, "pwsh.exe"))
            .TryFirst(File.Exists)
            .GetValueOrDefault("powershell.exe");

    /// <summary>
    /// The folders of Deskbar's own PATH, then of the user's and the machine's as the registry holds them now (Environment
    /// reads those from the registry on each call, %VARS% expanded), quotes and blanks dropped. Repeats are harmless: the
    /// first folder that holds the program wins.
    /// </summary>
    public static IEnumerable<string> SearchFolders() =>
        new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine }
            .SelectMany(target => (Environment.GetEnvironmentVariable("PATH", target) ?? "")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(folder => folder.Trim('"'))
            .Where(folder => folder.Length > 0);

    /// <summary>
    /// The PATH a program Deskbar starts should get: Deskbar's own, then every folder of the user's and the machine's
    /// PATH as the registry holds them now that Deskbar's own lacks. A Deskbar started before the setup window put Git or
    /// gh on the user's PATH still holds the PATH of its own start, and `claude --bg` run with that would not find the Git
    /// Claude Code needs until Deskbar restarts. Only folders are added, never reordered, so whatever a program found
    /// before it still finds first.
    /// </summary>
    public static string FreshPath()
    {
        var own = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Process) ?? "";
        var known = own.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(folder => folder.Trim('"').TrimEnd('\\'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = SearchFolders()
            .Where(folder => !known.Contains(folder.TrimEnd('\\')))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return added.Count == 0 ? own : string.Join(';', new[] { own.TrimEnd(';') }.Concat(added).Where(part => part.Length > 0));
    }
}
