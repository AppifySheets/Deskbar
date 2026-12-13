using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Remote;

// WHY A HOSTED SESSION ENDED, AS ITS BACKGROUND JOB RECORDED IT (Deskbar task 16e20e78).
//
// The case that asked for it: an inbox task started on a paired server, and within a minute its task read "Ran on <server>
// and ended." and nothing else. The session had set no status line, written no comment and left no transcript (the mirror
// of step 6 found no file to copy), so from the client there was no way to tell a failed start from a session that had
// nothing to do.
//
// Claude Code keeps every background job's record in ~/.claude/jobs/<short id>/state.json, the short id being the one
// `claude --bg` printed (the folder name is the record's "daemonShort"). Measured 2026-12-13 on 1,755 records, CLI 2.1.346:
//   state   done 1264, stopped 426, working 30, blocked 22, failed 13
//   detail  the job's own last line: a status ("stuck on a startup dialog", "exit 4", "stopped") or what it was doing
//   output  {"result": "<the session's final words>"} once it finished a turn with a result, else null
// So the server reads that file for each ended hosted session and sends what it says along with the session's row
// (HostedRow.Outcome); the client puts it on the task. An older server sends none, and the task reads as it did.
public sealed record HostedOutcome(string State, string? Detail, string? Result)
{
    // How much of the session's last words travel: the reason goes into one status line, and a whole final report would
    // bury the line on the bar.
    public const int MaxLength = 240;

    /// <summary>
    /// The record of one background job, from its state.json's text. None for text that is not a job record (no "state").
    /// </summary>
    public static Maybe<HostedOutcome> Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "state") is not { } state) return Maybe<HostedOutcome>.None;
            var result = root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Object ? Text(output, "result") : null;
            // Cut here, not only in Reason (review finding 4): the record travels whole on every set of rows for a day, and
            // a link frame over its limit ends the connection, so text nobody controls is kept short before it is sent.
            return new HostedOutcome(state, Short(Text(root, "detail")), Short(result));
        }
        catch (JsonException)
        {
            return Maybe<HostedOutcome>.None;
        }
    }

    /// <summary>
    /// Whether the record is the job's last word: done, stopped or failed. A "working" or "blocked" record is the job as it
    /// was mid-turn, with a progress line for its detail ("checking Loki errors, 11 edits so far"), and the process can be
    /// gone a moment before Claude Code writes the final state (review finding 1): such a record is no reason, and the
    /// server sends none until the final one is written.
    /// </summary>
    public bool IsFinal => State is "done" or "stopped" or "failed";

    /// <summary>
    /// The job record of the session with this short id under <paramref name="jobsRoot"/> (~/.claude/jobs), none when there
    /// is no such record or it cannot be read. The short id is checked to be a plain name first, since it came from the
    /// output of a process and becomes part of a path.
    /// </summary>
    public static Maybe<HostedOutcome> Of(string jobsRoot, string shortId)
    {
        if (shortId.Length == 0 || !shortId.All(char.IsAsciiLetterOrDigit)) return Maybe<HostedOutcome>.None;
        try
        {
            var file = Path.Combine(jobsRoot, shortId, "state.json");
            return File.Exists(file) ? Parse(File.ReadAllText(file)) : Maybe<HostedOutcome>.None;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Maybe<HostedOutcome>.None;
        }
    }

    /// <summary>
    /// What the task is told, in a few words: for a failed job what made it fail ("failed: stuck on a startup dialog"),
    /// for a stopped one that it was stopped, otherwise the session's last words, or its last line when it left none.
    /// None when the record says nothing worth a line.
    /// </summary>
    public Maybe<string> Reason() => Cut(State switch
    {
        "failed" => Detail is { Length: > 0 } why && why != "failed" ? $"failed: {why}" : "failed",
        "stopped" => Detail is { Length: > 0 } why && why != "stopped" ? $"stopped: {why}" : "stopped",
        _ => Result is { Length: > 0 } words ? words : Detail ?? "",
    });

    // One line, at most MaxLength characters, none when empty: a final report's line breaks and spacing are folded so the
    // status line stays one line.
    static Maybe<string> Cut(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length == 0 ? Maybe<string>.None
            : line.Length <= MaxLength ? line
            : line[..(MaxLength - 1)].TrimEnd() + "…";
    }

    // Text kept to twice a reason's length: enough for Reason to fold and cut, small on the wire.
    static string? Short(string? text) => text is { Length: > 2 * MaxLength } ? text[..(2 * MaxLength)] : text;

    static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
