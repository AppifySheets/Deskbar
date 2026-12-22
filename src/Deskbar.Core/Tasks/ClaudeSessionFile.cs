using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE SESSION A CLAUDE PROCESS SAYS IT RUNS, from the file Claude Code keeps per process, <claude home>/sessions/<pid>.json.
//
// WHY IT IS NEEDED (Deskbar-reports #186 and #187). A background session carries its id on its command line; a session opened
// in VS Code or typed as plain `claude` does not (`claude.exe --output-format stream-json --verbose --input-format
// stream-json`), so the owner walk found no session and `memory stop` refused everything under it. The file names it:
//
//   {"pid":61592,"sessionId":"bd714ba8-...","procStart":"134423933208159752","kind":"interactive","entrypoint":"claude-vscode",...}
//
// PROOF, NOT A GUESS. `memory stop` trusts the owner, and a file can outlive its process and meet a reused pid. procStart is
// the process's creation time as a Windows FILETIME, equal to the tick to what GetProcessTimes gives (measured 2026-12-22,
// Claude Code 2.1.355), so the file counts only when the pid and that time both match the sampled process. A file without
// procStart, one half written, or a process whose start could not be read names nothing.

/// <summary>
/// The session a running claude process names in its session file. Headless is a `claude -p` or Agent SDK run (entrypoint
/// "sdk-..."), usually a helper some session started.
/// </summary>
public sealed record ClaudeSessionFile(string SessionId, bool Headless)
{
    /// <summary>What the file's text says about this very process, or None when it is not certainly about it (see the header).</summary>
    public static Maybe<ClaudeSessionFile> For(ProcessSample process, string json)
    {
        try
        {
            return JsonNode.Parse(json) is JsonObject file
                && process.Started is { } started
                && Text(file, "pid") == process.ProcessId.ToString(CultureInfo.InvariantCulture)
                && Text(file, "procStart") == started.ToFileTime().ToString(CultureInfo.InvariantCulture)
                && Guid.TryParseExact(Text(file, "sessionId"), "D", out var id)
                    ? new ClaudeSessionFile(id.ToString("D"), Text(file, "entrypoint").StartsWith("sdk-", StringComparison.Ordinal))
                    : Maybe<ClaudeSessionFile>.None;
        }
        // Not JSON, a key written twice (JsonObject finds that out on the first lookup), or text that is not valid Unicode
        // (half a surrogate pair, found when the string is read).
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return Maybe<ClaudeSessionFile>.None;
        }
    }

    // The value as text whether Claude Code writes it as a string or a number; "" when it is not there.
    static string Text(JsonObject file, string name) => file[name] is JsonValue value ? value.ToString() : "";
}
