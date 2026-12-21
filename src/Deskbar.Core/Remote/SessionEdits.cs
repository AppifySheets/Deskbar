using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// WHICH UNCOMMITTED CHANGES OF A SHARED CHECKOUT A SESSION MADE (Deskbar-reports #176, 2026-12-21).
//
// WHY. A recurring task pinned to a server started on the PC every hour. Its runs work in the repo's main checkout itself
// and change nothing, but that checkout held someone else's uncommitted changes, and git cannot say whose they are. So
// every earlier run answered for them ("an earlier session of this task left work here"), and always would.
//
// THE EVIDENCE is the session's transcript, its subagents' included. A changed file is the session's when
//   1. an editing call that did not fail names it (Edit, Write, Serena's edits), or
//   2. it was last written while one of its calls that can write was running. A shell command does not say what it writes,
//      so the clock stands in for that.
// A deleted file has no write time: it is the session's when a shell command that deletes or moves names it or a folder
// above it, or when the nearest folder above it that is still there was last changed during a call that can write. Only
// naming it is not enough: a run that wrote "Foo.cs is deleted there" in a comment would hold the start for good.
//
// WHERE IT IS WRONG. Someone else's write in the same seconds as a call counts as the session's: the start stays on this
// PC, which is safe. So does a `git stash` and `git stash pop` (or a pull with --autostash) by the session, which writes
// every changed file again. A file the session changed by shell, and somebody else changed again later, does not count: the start
// goes, and the change is still in the checkout, where nothing touches it.
public static class SessionEdits
{
    // One tool call: when it ran, whether it failed, where, and with what words.
    sealed record Call(string Name, string Cwd, DateTimeOffset From, DateTimeOffset To, bool Failed, IReadOnlyList<string> Paths, string Command);

    // A file's time and a transcript line's are taken by different clocks reads; this much apart is still the same moment.
    static readonly TimeSpan Slack = TimeSpan.FromSeconds(1);

    // Serena writes this file on its own when it opens a project, so its time says nothing about the session's work. An
    // editing call that names it still counts.
    const string SerenaProject = ".serena/project.yml";

    static readonly IReadOnlySet<string> ReadingTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "Read", "Grep", "Glob", "LS", "LSP", "NotebookRead", "WebFetch", "WebSearch", "ToolSearch", "AskUserQuestion", "TodoWrite",
        "TaskCreate", "TaskUpdate", "TaskGet", "TaskList", "TaskOutput", "ListAgents", "SendMessage", "ScheduleWakeup",
        // A subagent's own calls are in its own transcript, which the caller hands in beside the session's.
        "Agent", "Task",
    };

    // An MCP server's reading tools, by the verb its tool names begin with (mcp__serena__find_symbol).
    static readonly string[] ReadingVerbs = ["find_", "get_", "list_", "read_", "search_"];

    static bool CanWrite(string tool) =>
        !ReadingTools.Contains(tool)
        && !(tool.StartsWith("mcp__", StringComparison.Ordinal)
             && tool[(tool.LastIndexOf("__", StringComparison.Ordinal) + 2)..] is var verb
             && ReadingVerbs.Any(v => verb.StartsWith(v, StringComparison.Ordinal)));

    /// <summary>
    /// The files of <paramref name="changed"/> (repo-relative, as git lists them) in the checkout <paramref name="folder"/>
    /// that the session changed. <paramref name="lines"/> are its transcript's lines and its subagents'.
    /// <paramref name="writtenAt"/> gives a file's or folder's last write time, none when it is not there.
    /// </summary>
    public static IReadOnlyList<string> Of(IEnumerable<string> lines, string folder, IReadOnlyList<string> changed, Func<string, Maybe<DateTimeOffset>> writtenAt)
    {
        var calls = Calls(lines).Where(call => CanWrite(call.Name)).ToList();
        bool During(DateTimeOffset at) => calls.Any(call => at >= call.From - Slack && at <= call.To + Slack);
        return changed.Where(path => calls.Any(call => Edits(call, folder, path)) || Written(folder, path, writtenAt, During, calls)).ToList();
    }

    /// <summary>
    /// The same for a session whose transcript is gone (Claude Code deletes old ones): the files last written while it was
    /// on the task, since nothing says what it did then.
    /// </summary>
    public static IReadOnlyList<string> Within(DateTimeOffset from, DateTimeOffset to, string folder, IReadOnlyList<string> changed, Func<string, Maybe<DateTimeOffset>> writtenAt) =>
        changed.Where(path => Written(folder, path, writtenAt, at => at >= from - Slack && at <= to + Slack, [])).ToList();

    static bool Written(string folder, string path, Func<string, Maybe<DateTimeOffset>> writtenAt, Func<DateTimeOffset, bool> during, IReadOnlyList<Call> calls)
    {
        if (path.Replace('\\', '/').Equals(SerenaProject, StringComparison.OrdinalIgnoreCase)) return false;
        var full = Full(folder, path);
        if (writtenAt(full).TryGetValue(out var at)) return during(at);
        // Deleted (see the header).
        return calls.Any(call => Deletes(call, folder, path))
            || SessionMove.Ancestors(full).Skip(1)
                .TakeWhile(above => above.Length >= Slashed(folder).Length)
                .Select(writtenAt)
                .TryFirst(time => time.HasValue)
                .Match(time => during(time.Value), () => false);
    }

    static readonly Regex DeletingWord = new(@"\b(rm|rmdir|rd|mv|move|del|erase|ren|unlink|Remove-Item|Move-Item|Rename-Item|git\s+clean)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Whether a shell command deletes or moves the file or a folder above it: it has such a word, and one of its arguments
    // is that path, from the checkout's top or in full. A path given any other way is left to the folder's time (Written).
    static bool Deletes(Call call, string folder, string path) =>
        !call.Failed && DeletingWord.IsMatch(call.Command)
        && SessionMove.Ancestors(Slashed(path)).ToList() is var targets
        && call.Command.Split([' ', '\t', '\r', '\n', '"', '\'', ';', '|', '&', '(', ')', ','], StringSplitOptions.RemoveEmptyEntries)
            .Select(Slashed)
            .Select(word => word.StartsWith(@".\", StringComparison.Ordinal) ? word[2..] : word)
            .Any(word => targets.Any(target => Same(word, Full(folder, target))
                || (Same(word, target) && !WorktreeOwnership.IsWorktree(call.Cwd))));

    // Whether an editing call names the file: by its full path, or by a path from the checkout's top (Serena's
    // relative_path), which only counts when the call was not made from a worktree, where the same path is another file.
    static bool Edits(Call call, string folder, string path) =>
        !call.Failed && call.Paths.Any(named => Slashed(named) is var given
            && (Same(given, Full(folder, path)) || (Same(given, Slashed(path)) && !WorktreeOwnership.IsWorktree(call.Cwd))));

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // Backslashes by hand, not Path: Core's tests also run on Linux.
    static string Slashed(string path) => path.Replace('/', '\\').TrimEnd('\\');

    static string Full(string folder, string path) => Slashed(folder) + "\\" + Slashed(path);

    // Every tool call of the transcripts, from the line that made it to the line with its result. A call with no result
    // (the session was stopped during it), or one in the background, may have run until the transcripts' last line. Claude
    // Code moves a long command to the background by itself too: its input does not say so, its result's line does
    // (toolUseResult.backgroundTaskId). A Monitor's result always comes back at once.
    static IReadOnlyList<Call> Calls(IEnumerable<string> lines)
    {
        var made = new List<(string Id, Call Call, bool Background)>();
        var results = new Dictionary<string, (DateTimeOffset At, bool Failed, bool Background)>(StringComparer.Ordinal);
        var last = DateTimeOffset.MinValue;
        foreach (var line in lines)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !DateTimeOffset.TryParse(Text(root, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) continue;
                if (at > last) last = at;
                if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
                    || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) continue;
                foreach (var block in content.EnumerateArray().Where(b => b.ValueKind == JsonValueKind.Object))
                    if (Text(block, "type") == "tool_use" && block.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object)
                        made.Add((Text(block, "id"),
                            new Call(Text(block, "name"), Text(root, "cwd"), at, at, false,
                                new[] { "file_path", "notebook_path", "relative_path" }.Select(key => Text(input, key)).Where(path => path.Length > 0).ToList(),
                                Text(input, "command")),
                            Text(block, "name") == "Monitor" || input.TryGetProperty("run_in_background", out var background) && background.ValueKind == JsonValueKind.True));
                    else if (Text(block, "type") == "tool_result")
                        results[Text(block, "tool_use_id")] = (at, block.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True,
                            root.TryGetProperty("toolUseResult", out var outcome) && outcome.ValueKind == JsonValueKind.Object
                                && Text(outcome, "backgroundTaskId").Length > 0);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                // Not JSON (a line cut off mid-write), or text that is not valid Unicode: it says nothing.
            }
        }
        return made.Select(m => results.TryGetValue(m.Id, out var result)
                ? m.Call with { To = m.Background || result.Background ? last : result.At, Failed = result.Failed }
                : m.Call with { To = last })
            .ToList();
    }

    static string Text(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
}
