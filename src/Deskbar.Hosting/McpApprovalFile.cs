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
    /// Answers for every server of the folder's .mcp.json not decided yet, in its settings.local.json: the ones
    /// <paramref name="answer"/> approves join enabledMcpjsonServers and the others disabledMcpjsonServers (McpAnswer.Split:
    /// every server for "Use them", none for "Start without them", the ticked ones for the card, Deskbar task 8495fd3e).
    /// The names answered, or a failure saying why nothing was written (no server waits, the file cannot be read or
    /// written). Runs off the UI thread or on it alike: the files are small.
    /// </summary>
    public static Result<IReadOnlyList<string>> Answer(string folder, McpAnswer answer)
    {
        try
        {
            var names = Pending(folder);
            if (names.Count == 0) return Result.Failure<IReadOnlyList<string>>($"No MCP server in {McpPath(folder)} waits for an answer.");
            var (use, without) = answer.Split(names);
            var path = LocalPath(folder);
            return Both(Read(path), use, without)
                .Tap(text => Replace(path, text))
                .Tap(_ => KeepInMainCheckout(folder, use, without))
                .Map(_ => names);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Result.Failure<IReadOnlyList<string>>(e.Message);
        }
    }

    // A settings.local.json text with both lists answered, in one text so the file is written once. An empty list changes
    // nothing; both empty is not possible here (the callers have at least one name), and would fail in Answered anyway.
    static Result<string> Both(string? text, IReadOnlyList<string> use, IReadOnlyList<string> without)
    {
        Result<string?> After(Result<string?> before, IReadOnlyList<string> names, bool approve) =>
            names.Count == 0 ? before : before.Bind(t => McpApproval.Answered(t, names, approve).Map(written => (string?)written));
        return After(After(Result.Success(text), use, true), without, false).Map(written => written!);
    }

    /// <summary>
    /// Before a session starts in a task worktree (<c>&lt;main&gt;\.claude\worktrees\&lt;name&gt;</c>): every server of its
    /// .mcp.json not decided yet that the main checkout's settings.local.json already answers is answered the same way in
    /// the worktree's own file, so the session does not stop at the question again (McpApproval's ONE ANSWER PER
    /// REPOSITORY). The names carried over, none when there was nothing to carry; a failure only when a file could not be
    /// read or written, which leaves the session to ask as before.
    /// </summary>
    public static Result<IReadOnlyList<string>> Inherit(string folder)
    {
        try
        {
            if (!McpApproval.MainCheckoutOf(folder).TryGetValue(out var main)) return Result.Success<IReadOnlyList<string>>([]);
            var pending = Pending(folder);
            if (pending.Count == 0) return Result.Success<IReadOnlyList<string>>([]);
            var (use, without) = McpApproval.Carried(pending, Read(LocalPath(main)));
            if (use.Count + without.Count == 0) return Result.Success<IReadOnlyList<string>>([]);
            var path = LocalPath(folder);
            // Both answers go into one text before it is written once (Carried keeps a name out of one of the two lists).
            return Both(Read(path), use, without)
                .Tap(text => Replace(path, text))
                .Map(_ => (IReadOnlyList<string>)[.. use, .. without]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Result.Failure<IReadOnlyList<string>>(e.Message);
        }
    }

    // The answer just written for a task worktree is written into its main checkout's settings.local.json too, so the next
    // worktree of the repository inherits it (Inherit). Only when the main checkout has the same .mcp.json servers named:
    // a server the main checkout does not know is not decided there. Best effort: the worktree's own answer stands
    // whatever happens here, and a main checkout file Deskbar may not rewrite (comments, not an object) is left alone.
    // Only names the main checkout has NOT decided are added (review of the change, task 534e52bb): an answer given for a worktree never
    // moves a server from one of the main checkout's lists to the other, because that would change what the person's own
    // checkout runs without anyone being asked about that folder. Everything, reads included, is inside the try, so a
    // failure here can never turn the worktree's written answer into a reported failure (which would skip the respawn).
    static void KeepInMainCheckout(string folder, IReadOnlyList<string> use, IReadOnlyList<string> without)
    {
        if (!McpApproval.MainCheckoutOf(folder).TryGetValue(out var main)) return;
        try
        {
            var path = LocalPath(main);
            var local = Read(path);
            var known = McpApproval.Servers(Read(McpPath(main))).ToHashSet(StringComparer.Ordinal);
            var (decidedUse, decidedWithout) = McpApproval.Carried([.. use, .. without], local);
            bool Open(string name) => known.Contains(name) && !decidedUse.Contains(name) && !decidedWithout.Contains(name);
            // A per-server pick (task 8495fd3e) keeps both halves: the ticked ones approved, the others refused there too.
            var (keptUse, keptWithout) = (use.Where(Open).ToList(), without.Where(Open).ToList());
            if (keptUse.Count + keptWithout.Count == 0) return;
            Both(local, keptUse, keptWithout).Tap(text => Replace(path, text));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The worktree's answer was written; the next worktree asks again, as it did before this was added.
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
