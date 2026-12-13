using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Hosting;

// APPROVING A PROJECT'S MCP SERVERS, THE DISK HALF (Deskbar task e0324eb0). McpApproval decides; this reads the folder's
// .mcp.json and the settings files Claude Code reads for it, and writes the answer into the folder's
// .claude\settings.local.json, the file Claude Code's own dialog writes (measured, McpApproval's header).
//
// Used on both sides of a pairing: by this PC for its own sessions (McpQuestions in the App) and by a server for a session
// it hosts (HostedSessionActs.AnswerStart). The write goes to a file beside it and is moved over it, as ClaudeTrustFile
// writes .claude.json, so a session starting at that moment reads the old file or the new one, never half of one.
public static class McpApprovalFile
{
    /// <summary>The project's .mcp.json in <paramref name="folder"/>.</summary>
    public static string McpPath(string folder) => Path.Combine(folder, ".mcp.json");

    /// <summary>The folder's own settings.local.json, which the answer is written to.</summary>
    public static string LocalPath(string folder) => Path.Combine(folder, ".claude", "settings.local.json");

    // The user's settings: %CLAUDE_CONFIG_DIR%\settings.json when that is set, as Claude Code reads it, else ~\.claude.
    static string UserPath =>
        Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } dir
            ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"), "settings.json");

    /// <summary>
    /// The servers of the folder's .mcp.json that no settings file decides yet (McpApproval.Pending): the user's settings,
    /// the project's .claude\settings.json and its settings.local.json. None when there is no .mcp.json, or nothing to read.
    /// </summary>
    public static IReadOnlyList<string> Pending(string folder) =>
        McpApproval.Pending(Read(McpPath(folder)), [Read(UserPath), Read(Path.Combine(folder, ".claude", "settings.json")), Read(LocalPath(folder))]);

    /// <summary>
    /// Answers for every server of the folder's .mcp.json not decided yet: approved when <paramref name="use"/>, refused
    /// otherwise, in its settings.local.json. The names answered, or a failure saying why nothing was written (no server
    /// waits, the file cannot be read or written). Runs off the UI thread or on it alike: the files are small.
    /// </summary>
    public static Result<IReadOnlyList<string>> Answer(string folder, bool use)
    {
        try
        {
            var names = Pending(folder);
            if (names.Count == 0) return Result.Failure<IReadOnlyList<string>>($"No MCP server in {McpPath(folder)} waits for an answer.");
            var path = LocalPath(folder);
            return McpApproval.Answered(Read(path), names, use)
                .Tap(text => Replace(path, text))
                .Map(_ => names);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Result.Failure<IReadOnlyList<string>>(e.Message);
        }
    }

    // The file's text, or null when it is not there (a missing file decides nothing).
    static string? Read(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

    // The new text beside the file, then moved over it in one step (ClaudeTrustFile.Replace).
    static void Replace(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var beside = $"{path}.deskbar-{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(beside, text);
            File.Move(beside, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(beside)) File.Delete(beside);
        }
    }
}
