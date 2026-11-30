using System.Text.Json;
using System.Text.RegularExpressions;

namespace Deskbar.Core.Tasks;

// WHAT A STEP SAID WHEN IT ENDED, AND WHAT IT WAS CALLED WITH, the two things the terminal prints under and beside each tool
// call (task e89c5fa8: "i want to see progress in the chat as soon as claude starts working on it, similar to how it did in
// the vscode and terminal windows"). ClaudeChat's step label is a 60-character target ("Dock.cs", "dotnet test"); this adds:
//   * DETAIL, the call as the terminal writes it inside Bash(...) / Read(...): the whole first line of a command, a file's
//     path relative to the session's folder, a search's pattern, a URL. At most MaxDetailLength characters, redacted.
//   * RESULT, one short line for the chat's row ("260 lines", "+14 −3", "3 files", the error's first line, a command's
//     last line of output), at most MaxResultLength characters, redacted.
//   * OUTPUT, up to MaxOutputLines lines for the terminal's ⎿ block (a command's first lines of output, an edit's diff),
//     each at most MaxOutputLineLength characters and redacted, plus how many more lines there were.
//
// WHERE IT COMES FROM, as measured on this machine's transcripts on 2026-11-30 (structure only, the tests' lines are made
// up): the "user" line that carries a tool_result block also carries `toolUseResult`, Claude Code's structured copy of the
// result, whose shape depends on the tool:
//   * Read: {type:"text", file:{filePath, content, numLines, startLine, totalLines}}; only numLines is taken.
//   * Edit / MultiEdit: {filePath, oldString, newString, structuredPatch:[{oldStart, oldLines, newStart, newLines, lines:[
//     " context", "-old", "+new"]}], ...}; Write: {type:"create"|"update", content, structuredPatch}. The patch's lines are
//     the diff; a created file has no patch, and its line count is taken from content.
//   * Bash / PowerShell: {stdout, stderr, interrupted, isImage, noOutputExpected}.
//   * Grep: {mode, numFiles, filenames, numLines}; Glob: {numFiles, filenames, ...}.
//   * Agent: {status, totalToolUseCount, totalDurationMs, totalTokens, ...}.
//   * Anything else, or a failed call (is_error, where toolUseResult is usually a bare string), falls back to the
//     tool_result block's own content: a string, or text blocks.
// These lines are the big ones of a transcript (a Read carries the whole file), but the JSON is parsed whole by the builder
// anyway; what costs memory is what is KEPT, and that is the bounded strings above, never the file or the output itself.
//
// SECRETS. A command's output can print a token as easily as its command line can hold one, so every kept line goes through
// ClaudeChat.Redact, the same filter the labels use. Like the labels, this is a filter and not a guarantee.
public static class ChatStepResults
{
    internal const int MaxDetailLength = 300;
    internal const int MaxResultLength = 140;
    internal const int MaxOutputLines = 8;
    internal const int MaxOutputLineLength = 220;

    /// <summary>What a finished step showed: one line for the chat, and the terminal's lines under the call.</summary>
    internal sealed record Outcome(string Result, string Output, int More);

    static readonly Outcome Nothing = new("", "", 0);

    // ---- the call ----------------------------------------------------------------------------------------------------

    /// <summary>The call as the terminal writes it in the parentheses after the tool's name, or empty.</summary>
    internal static string DetailOf(string tool, JsonElement input, string? cwd)
    {
        string? Str(string name) =>
            input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var detail = tool switch
        {
            "Read" or "Edit" or "Write" or "MultiEdit" => Relative(Str("file_path"), cwd),
            "NotebookRead" or "NotebookEdit" => Relative(Str("notebook_path"), cwd),
            "Bash" or "PowerShell" => FirstLine(Str("command")),
            "Grep" => Str("pattern") is { } pattern ? $"pattern: \"{pattern}\"" + (Relative(Str("path"), cwd) is { Length: > 0 } path ? $", path: \"{path}\"" : "") : null,
            "Glob" => Str("pattern") is { } glob ? $"pattern: \"{glob}\"" : null,
            "LS" => Relative(Str("path"), cwd),
            "WebFetch" => Str("url"),
            "WebSearch" or "ToolSearch" => Str("query"),
            "Agent" or "Task" => Str("description") ?? Str("subagent_type"),
            "Skill" => Str("skill"),
            "TaskCreate" => Str("subject"),
            "TaskUpdate" => Str("taskId") is { } id ? "#" + id + (Str("status") is { } status ? " " + status : "") : null,
            _ => null,
        };
        return Cut(ClaudeChat.Redact(detail) ?? "", MaxDetailLength);
    }

    // A path inside the session's folder is written relative to it, as the terminal does; one outside stays whole.
    static string? Relative(string? path, string? cwd)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (string.IsNullOrWhiteSpace(cwd)) return path;
        var folder = cwd.TrimEnd('/', '\\');
        return path.Length > folder.Length + 1 && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && path[folder.Length] is '/' or '\\'
            ? path[(folder.Length + 1)..]
            : path;
    }

    static string? FirstLine(string? text) =>
        text?.Split('\n').Select(l => l.TrimEnd('\r')).FirstOrDefault(l => l.Trim().Length > 0)?.Trim();

    // ---- the result --------------------------------------------------------------------------------------------------

    /// <summary>
    /// What the step showed when it ended. <paramref name="structured"/> is the line's toolUseResult when this block is the
    /// line's only result (default otherwise), <paramref name="block"/> the tool_result block itself.
    /// </summary>
    internal static Outcome OutcomeOf(string tool, JsonElement block, JsonElement structured, bool failed)
    {
        try
        {
            if (failed) return FailedOutcome(ContentText(block));
            var known = structured.ValueKind == JsonValueKind.Object ? Structured(tool, structured) : null;
            return known ?? Plain(ContentText(block));
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or ArgumentException)
        {
            // A shape this does not know (a number where a string was, a new version): the step still ends, with no words.
            return Nothing;
        }
    }

    static Outcome? Structured(string tool, JsonElement r)
    {
        switch (tool)
        {
            case "Read" or "NotebookRead":
                return r.TryGetProperty("file", out var file) && Int(file, "numLines") is { } read
                    ? new Outcome(Lines(read), "", 0) : null;
            case "Edit" or "MultiEdit" or "Write" or "NotebookEdit":
                if (r.TryGetProperty("structuredPatch", out var patch) && patch.ValueKind == JsonValueKind.Array && patch.GetArrayLength() > 0)
                    return Diff(patch);
                if (Str(r, "type") == "create" && Str(r, "content") is { } created)
                    return new Outcome($"{Lines(CountLines(created))} written", "", 0);
                return null;
            case "Bash" or "PowerShell":
                return Command(Str(r, "stdout") ?? "", Str(r, "stderr") ?? "", r.TryGetProperty("interrupted", out var i) && i.ValueKind == JsonValueKind.True);
            case "Grep":
                return Str(r, "mode") == "content" && Int(r, "numLines") is { } lines ? new Outcome(Lines(lines), "", 0)
                    : Int(r, "numFiles") is { } files ? new Outcome(Files(files), "", 0) : null;
            case "Glob":
                return Int(r, "numFiles") is { } found ? new Outcome(Files(found), "", 0) : null;
            case "Agent" or "Task":
                if (Int(r, "totalToolUseCount") is not { } uses) return null;
                var took = Int(r, "totalDurationMs") is { } ms ? " · " + Duration(TimeSpan.FromMilliseconds((double)ms)) : "";
                return new Outcome($"Done · {(uses == 1 ? "1 tool use" : $"{uses} tool uses")}{took}", "", 0);
            default:
                return null;
        }
    }

    // An edit's diff: "+14 −3" for the chat, the hunks' lines for the terminal (context lines kept, as the terminal shows).
    static Outcome Diff(JsonElement patch)
    {
        var lines = patch.EnumerateArray()
            .Where(h => h.ValueKind == JsonValueKind.Object && h.TryGetProperty("lines", out var l) && l.ValueKind == JsonValueKind.Array)
            .SelectMany(h => h.GetProperty("lines").EnumerateArray())
            .Where(l => l.ValueKind == JsonValueKind.String)
            .Select(l => l.GetString() ?? "")
            .ToList();
        var added = lines.Count(l => l.StartsWith('+'));
        var removed = lines.Count(l => l.StartsWith('-'));
        var shown = lines.Take(MaxOutputLines).Select(OutputLine).ToList();
        return new Outcome($"+{added} −{removed}", string.Join("\n", shown), lines.Count - shown.Count);
    }

    // A command's output: its first lines for the terminal, its LAST line for the chat (a build or a test run ends with its
    // verdict: "Build succeeded.", "Passed! - Failed: 0, Passed: 980"), "no output" when it printed nothing.
    static Outcome Command(string stdout, string stderr, bool interrupted)
    {
        var text = stderr.Trim().Length == 0 ? stdout : stdout.Trim().Length == 0 ? stderr : stdout.TrimEnd() + "\n" + stderr;
        var lines = Meaningful(text);
        var result = interrupted ? "interrupted" : lines.Count == 0 ? "no output" : Cut(ClaudeChat.Redact(lines[^1].Trim()) ?? "", MaxResultLength);
        var shown = lines.Take(MaxOutputLines).Select(OutputLine).ToList();
        return new Outcome(result, string.Join("\n", shown), lines.Count - shown.Count);
    }

    // A failed step: its error's first meaningful line for the chat (Claude Code opens a failed command's text with
    // "Exit code 1", which says less than the line after it), the text's first lines for the terminal.
    static Outcome FailedOutcome(string text)
    {
        var lines = Meaningful(text);
        var first = lines.FirstOrDefault(l => !ExitCode.IsMatch(l)) ?? lines.FirstOrDefault() ?? "";
        var shown = lines.Take(MaxOutputLines).Select(OutputLine).ToList();
        return new Outcome(Cut(ClaudeChat.Redact(first.Trim()) ?? "", MaxResultLength), string.Join("\n", shown), lines.Count - shown.Count);
    }

    static readonly Regex ExitCode = new(@"^\s*Exit code -?\d+\s*$", RegexOptions.Compiled);

    // Any other tool: the result's text, its first line for the chat and its first lines for the terminal.
    static Outcome Plain(string text)
    {
        var lines = Meaningful(text);
        if (lines.Count == 0) return Nothing;
        var shown = lines.Take(MaxOutputLines).Select(OutputLine).ToList();
        return new Outcome(Cut(ClaudeChat.Redact(lines[0].Trim()) ?? "", MaxResultLength), string.Join("\n", shown), lines.Count - shown.Count);
    }

    // The text's lines with the blank ones at both ends taken off (blank lines inside stay: they are part of the output).
    static List<string> Meaningful(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var start = lines.FindIndex(l => l.Trim().Length > 0);
        if (start < 0) return [];
        var end = lines.FindLastIndex(l => l.Trim().Length > 0);
        return lines.GetRange(start, end - start + 1);
    }

    static string OutputLine(string line) => Cut(ClaudeChat.Redact(line.Replace('\t', ' ').TrimEnd()) ?? "", MaxOutputLineLength);

    // The tool_result block's text: its content string, or its text blocks joined. A picture or other block adds nothing.
    static string ContentText(JsonElement block)
    {
        if (block.ValueKind != JsonValueKind.Object || !block.TryGetProperty("content", out var content)) return "";
        return content.ValueKind switch
        {
            JsonValueKind.String => content.GetString() ?? "",
            JsonValueKind.Array => string.Join("\n", content.EnumerateArray()
                .Where(b => b.ValueKind == JsonValueKind.Object && Str(b, "type") == "text")
                .Select(b => Str(b, "text") ?? "")),
            _ => "",
        };
    }

    static int CountLines(string text) => text.Length == 0 ? 0 : text.TrimEnd('\n').Count(c => c == '\n') + 1;

    static string Lines(int count) => count == 1 ? "1 line" : $"{count} lines";
    static string Files(int count) => count == 1 ? "1 file" : $"{count} files";

    /// <summary>"40 s", "1 m 12 s", "2 h 5 m": a span the way the chat and the working line write it.</summary>
    public static string Duration(TimeSpan span) =>
        span < TimeSpan.FromMinutes(1) ? $"{Math.Max(1, (int)span.TotalSeconds)} s"
        : span < TimeSpan.FromHours(1) ? $"{(int)span.TotalMinutes} m {span.Seconds} s"
        : $"{(int)span.TotalHours} h {span.Minutes} m";

    static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static int? Int(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
}
