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

    /// <summary>The compare key of a path: full path, backslashes, no trailing slash, upper-invariant.</summary>
    public static string Key(string path) =>
        Path.GetFullPath(Slashes(path)).TrimEnd('\\').ToUpperInvariant();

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
