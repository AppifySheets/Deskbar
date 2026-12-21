using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHICH TASKS OWN A WORKTREE, READ FROM THEIR TRANSCRIPTS (Deskbar task f3a15645, 2026-12-05). Design:
// docs/superpowers/specs/2026-12-05-done-task-cleanup-design.md, "Who owns a worktree".
//
// WHY. A worktree may only be removed when every task that worked in it is Closed (WorktreeSweep), so Deskbar must know
// who worked in it. Every transcript line carries a `cwd`: a session that entered a worktree has hundreds of lines with
// that path and a few with the repo root.
//
// THE RULE. A session OWNS a worktree when it is the session's LAST worktree cwd, or when at least MinimumLines of its
// lines are there. A session that only peeked into another worktree (a reviewer, the manager, an inventory) owns
// nothing there, so a long-lived open task cannot pin worktrees it merely read. A session's recorded
// TaskSession.Folder that is itself a worktree (one started there, as the SessionStart hook records it) owns it too.
//
// THE COMPARE KEY. A transcript says `e:/repos/T/.claude/worktrees/x` where git says `E:\repos\T\.claude\worktrees\x`,
// so every comparison goes through Key: full path, backslashes, no trailing slash, upper-case.
//
// PURE. Nothing here reads a file: the caller hands in the transcript lines (or, for Owners, a function that does).
public static class WorktreeOwnership
{
    /// <summary>How many transcript lines in a worktree make a session its owner even when it moved on (my call, the spec's 10).</summary>
    public const int MinimumLines = 10;

    // The folder every Claude worktree lives under, in backslash form (paths are normalised to backslashes first).
    const string Marker = @"\.claude\worktrees\";

    static string Slashes(string path) => path.Replace('/', '\\');

    /// <summary>
    /// The compare key of a path: full path, backslashes, no trailing slash, upper-invariant. An empty (or blank) path
    /// keys to "", which matches no real path.
    /// </summary>
    // Why the empty case (report Deskbar-reports#164, 2026-12-20): a hosted session can be on the board with Folder ""
    // (the folder lives on the server, and a closed task's entry may never have learned it). Path.GetFullPath("") throws
    // ArgumentException, and TaskBoard.Refolder keys EVERY session's folder, so one such session made every worktree
    // removal of the sweep fail ("The path is empty") after its processes had already been ended. A session with no
    // folder is in no worktree, so "" is the honest answer; callers that must not treat "" as a match check its length.
    public static string Key(string path) =>
        string.IsNullOrWhiteSpace(path) ? "" : Path.GetFullPath(Slashes(path)).TrimEnd('\\').ToUpperInvariant();

    // Index just past the marker, or -1 when the path is not inside <repo>\.claude\worktrees\<name>.
    static int NameStart(string slashed)
    {
        var at = slashed.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
        var start = at + Marker.Length;
        return at >= 0 && start < slashed.Length && slashed[start] != '\\' ? start : -1;
    }

    /// <summary>Whether the path is a worktree or inside one (it has the <c>\.claude\worktrees\name</c> marker, either slash).</summary>
    public static bool IsWorktree(string path) => NameStart(Slashes(path)) >= 0;

    /// <summary>The <c>&lt;repo&gt;\.claude\worktrees\&lt;name&gt;</c> prefix of a deeper path; the path itself when it is not in a worktree.</summary>
    public static string WorktreeRoot(string path) =>
        Slashes(path) is var slashed && NameStart(slashed) is var start and >= 0
            ? slashed.IndexOf('\\', start) is var end and >= 0 ? slashed[..end] : slashed
            : path;

    /// <summary>
    /// The repo's main checkout a worktree path belongs to (the part before <c>\.claude\worktrees\</c>, backslashes, no
    /// trailing slash); none when the path is not in a worktree.
    /// </summary>
    public static Maybe<string> MainCheckoutOf(string path) =>
        Slashes(path) is var slashed && NameStart(slashed) is >= 0
            ? slashed[..slashed.IndexOf(Marker, StringComparison.OrdinalIgnoreCase)].TrimEnd('\\')
            : Maybe<string>.None;

    /// <summary>
    /// The owners of a worktree git lists at <paramref name="gitPath"/>, from the dictionary <see cref="Owners"/> makes.
    /// Owner keys come from <see cref="WorktreeRoot"/>, which stops at the first folder under `worktrees\`, while git may
    /// list a nested name (`worktrees\a\b`): review finding 7. An owner counts when its key IS the path, when the path is
    /// inside the key, or when the key is inside the path, so a nested layout never loses an owner. Wrongly keeping a
    /// worktree is safe; wrongly removing one is not.
    /// </summary>
    public static IReadOnlyList<WorktreeOwner> OwnersOf(IReadOnlyDictionary<string, IReadOnlyList<WorktreeOwner>> owners, string gitPath) =>
        Key(gitPath) is var p
            ? owners
                .Where(kv => kv.Key == p || p.StartsWith(kv.Key + "\\", StringComparison.Ordinal) || kv.Key.StartsWith(p + "\\", StringComparison.Ordinal))
                .SelectMany(kv => kv.Value)
                .GroupBy(o => o.TaskId)
                .Select(g => g.First() with { SessionIds = g.SelectMany(o => o.SessionIds).Distinct().ToArray() })
                .ToArray()
            : [];

    /// <summary>
    /// Whether a command line names the folder: the folder text, in either slash, any case, followed by a boundary (end of
    /// text, a backslash, a quote, or a space). `...\worktrees\foo` must not match `...\worktrees\foo-bar\x`: review
    /// finding 2, a plain Contains made a neighbouring worktree's processes keep (or be ended with) this one.
    /// </summary>
    public static bool NamesFolder(string commandLine, string folder) =>
        Slashes(folder).TrimEnd('\\') is { Length: > 0 } needle
        && Slashes(commandLine) is var line
        && Enumerable.Range(0, line.Length)
            .Where(i => line.AsSpan(i).StartsWith(needle, StringComparison.OrdinalIgnoreCase))
            .Any(i => i + needle.Length >= line.Length || line[i + needle.Length] is '\\' or '"' or '\'' or ' ');

    // The cwd of one transcript line, None when the line is not JSON or has no string cwd.
    static Maybe<string> CwdOf(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("cwd", out var cwd)
                && cwd.ValueKind == JsonValueKind.String
                ? Maybe<string>.From(cwd.GetString()!)
                : Maybe<string>.None;
        }
        catch (JsonException)
        {
            return Maybe<string>.None;
        }
    }

    /// <summary>
    /// The worktree roots one session owns: its last worktree cwd, plus any with at least <see cref="MinimumLines"/>
    /// lines. Lines that are not JSON, or have no cwd, or whose cwd is not in a worktree are skipped.
    /// </summary>
    public static IReadOnlyList<string> WorkedIn(IEnumerable<string> transcriptLines)
    {
        var roots = transcriptLines
            .Select(CwdOf)
            .Where(c => c.HasValue && IsWorktree(c.Value))
            .Select(c => WorktreeRoot(c.Value))
            .ToArray();

        return roots
            .Where((_, i) => i == roots.Length - 1)
            .Concat(roots.GroupBy(Key).Where(g => g.Count() >= MinimumLines).Select(g => g.First()))
            .DistinctBy(Key)
            .ToArray();
    }

    // --- USE, as opposed to ownership (report Deskbar-reports#52, 2026-12-12) -----------------------------------------
    //
    // WHY. A shared worktree nobody owns in the sense above (a read-only mirror of origin/main that a repo's hook keeps
    // and every session's project skills run scripts from) was removed three times in one evening: the closed tasks whose
    // LAST worktree cwd it happened to be counted as its owners, and the open task that used it every morning only peeked,
    // which by design owns nothing. Owning still decides who may close a worktree; USE decides who is still relying on it.
    // A session USES a worktree when any of its lines has a cwd in it, or when one of its tool calls names a path in it
    // (a skill can run `python .claude/worktrees/main-mirror/x.py` without ever changing directory). WorktreeSweep keeps
    // a worktree an open task used lately (OpenUse), however briefly.

    // A path in a tool call's text that goes into <somewhere>\.claude\worktrees\<name>: an optional drive (`E:`), or a
    // Git Bash drive (`/e/`), then anything up to a separator, then the marker and the name. Quotes, spaces and shell
    // characters end it. A relative one (`.claude/worktrees/x`) is resolved against the line's cwd by the caller.
    static readonly System.Text.RegularExpressions.Regex MentionedPath = new(
        @"(?:[A-Za-z]:)?(?:[^\s""'<>|*?:;&()`]*[\\/])?\.claude[\\/]worktrees[\\/][^\s\\/""'<>|:*?;&()`]+",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    // `/e/repos/x` (Git Bash) is `E:\repos\x`; anything else is returned as it was.
    static string FromGitBash(string path) =>
        path.Length >= 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == '/'
            ? $"{char.ToUpperInvariant(path[1])}:\\{path[3..]}"
            : path;

    // Whether a path is rooted the way Windows reads it: a drive (`E:`) or a leading slash of either kind. Not
    // Path.IsPathRooted, which on the Linux test leg calls `E:\repos\x` relative and so joined it onto the cwd: the
    // paths here are always Windows paths out of a Windows transcript, whatever the machine judging them.
    static bool WindowsRooted(string path) =>
        (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':') || path.StartsWith('\\') || path.StartsWith('/');

    // Every string value inside a JSON element, depth first (a tool call's input is an object of strings, arrays, objects).
    internal static IEnumerable<string> Strings(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.String => [element.GetString()!],
            JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Strings(p.Value)),
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Strings),
            _ => [],
        };

    // The inputs of the tool calls in an assistant line (message.content[] items of type tool_use), empty otherwise.
    static IEnumerable<JsonElement> ToolInputs(JsonElement root) =>
        root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
        && message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
            ? content.EnumerateArray()
                .Where(c => c.ValueKind == JsonValueKind.Object
                    && c.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "tool_use"
                    && c.TryGetProperty("input", out _))
                .Select(c => c.GetProperty("input"))
                .ToArray()
            : [];

    // The worktree roots one line uses, with the line's time: its cwd when that is in a worktree, and every worktree
    // path its tool calls name. A line without a parseable timestamp says nothing (a use needs a when).
    static IEnumerable<(string Root, DateTimeOffset At)> UsesOf(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("timestamp", out var stamp) || stamp.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(stamp.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
                return [];
            var cwd = root.TryGetProperty("cwd", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "";
            var mentioned = ToolInputs(root)
                .SelectMany(Strings)
                .SelectMany(s => MentionedPath.Matches(s).Select(m => FromGitBash(m.Value)))
                // A relative path counts from the line's cwd; without a cwd it cannot be placed, so it is dropped.
                .Select(p => WindowsRooted(p) ? p : cwd.Length > 0 ? Path.Combine(Slashes(cwd), Slashes(p)) : "")
                .Where(p => p.Length > 0);
            return (IsWorktree(cwd) ? [cwd] : Array.Empty<string>())
                .Concat(mentioned)
                .Where(IsWorktree)
                .Select(p => (WorktreeRoot(p), at))
                .ToArray();
        }
        catch (Exception e) when (e is JsonException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Not JSON, or a "path" Path cannot take (an odd character in a command): this line says nothing.
            return [];
        }
    }

    /// <summary>
    /// The worktrees one session USED, each with the time of its latest use: any line whose cwd is in it, or whose tool
    /// calls name a path in it. Unlike <see cref="WorkedIn"/> a single line counts: this is for "is anyone still relying
    /// on it", never for "may it be removed".
    /// </summary>
    public static IReadOnlyList<(string Root, DateTimeOffset At)> Used(IEnumerable<string> transcriptLines) =>
        transcriptLines
            .SelectMany(UsesOf)
            .GroupBy(u => Key(u.Root))
            .Select(g => (g.First().Root, g.Max(u => u.At)))
            .ToArray();

    /// <summary>
    /// For each worktree (by <see cref="Key"/>), the latest use by a session of a task that is NOT Closed, with that
    /// task's title. <paramref name="used"/> reads a session's transcript (<see cref="Used"/>).
    /// </summary>
    public static IReadOnlyDictionary<string, WorktreeUse> OpenUse(TaskBoard board, Func<TaskSession, IReadOnlyList<(string Root, DateTimeOffset At)>> used) =>
        board.Tasks
            .Where(t => t.Status != TaskStatus.Closed)
            .SelectMany(t => t.Sessions.SelectMany(s => used(s)).Select(u => (Key: Key(u.Root), Use: new WorktreeUse(t.Title, u.At))))
            .GroupBy(x => x.Key)
            .ToDictionary(g => g.Key, g => g.MaxBy(x => x.Use.At).Use);

    /// <summary>The latest open-task use of the worktree git lists at <paramref name="gitPath"/>, nested names matched as <see cref="OwnersOf"/> does.</summary>
    public static Maybe<WorktreeUse> OpenUseOf(IReadOnlyDictionary<string, WorktreeUse> uses, string gitPath) =>
        Key(gitPath) is var p
        && uses
            .Where(kv => kv.Key == p || p.StartsWith(kv.Key + "\\", StringComparison.Ordinal) || kv.Key.StartsWith(p + "\\", StringComparison.Ordinal))
            .Select(kv => kv.Value)
            .MaxBy(u => u.At) is { } latest
            ? latest
            : Maybe<WorktreeUse>.None;

    // The last time the task moved to Closed (it can be closed, reopened and closed again), None if the log never says.
    static Maybe<DateTimeOffset> ClosedAt(TaskItem task) =>
        task.StatusLog.Where(c => c.To == TaskStatus.Closed).Select(c => c.At).Cast<DateTimeOffset?>().LastOrDefault() is { } at
            ? Maybe<DateTimeOffset>.From(at)
            : Maybe<DateTimeOffset>.None;

    /// <summary>
    /// For each worktree (by <see cref="Key"/>), the tasks that own it, one entry per task with the ids of its sessions
    /// that did. <paramref name="workedIn"/> reads a session's transcript (WorkedIn); a recorded Folder that is a
    /// worktree counts without reading anything.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<WorktreeOwner>> Owners(
        TaskBoard board, Func<TaskSession, IReadOnlyList<string>> workedIn) =>
        board.Tasks
            .SelectMany(t => t.Sessions.SelectMany(s => workedIn(s)
                .Concat(IsWorktree(s.Folder) ? [WorktreeRoot(s.Folder)] : [])
                .Select(Key)
                .Distinct()
                .Select(k => (Key: k, Task: t, Session: s.Id))))
            .GroupBy(x => x.Key)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<WorktreeOwner>)g
                    .GroupBy(x => x.Task.Id)
                    .Select(t => new WorktreeOwner(
                        t.Key,
                        t.First().Task.Title,
                        t.First().Task.Status,
                        ClosedAt(t.First().Task),
                        t.Select(x => x.Session).Distinct().ToArray()))
                    .ToArray());
}
