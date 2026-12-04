using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A BACKGROUND COMMAND CLAUDE CODE STOPPED FOR LOW MEMORY, AND THE SESSION STILL WAITING TO RUN IT AGAIN (Deskbar task
// c8277135, Petre: "this session was never notified to go back to working, should have been").
//
// What happened, measured on 2026-12-04 (iam.ge task f79630f2, session 47ef0643): the session ran its full test suite as a
// background command and waited. Claude Code stopped the command because the system was critically low on memory, and
// told the session so with a task-notification whose note ends "Do not start it again on your own, even if the work seems
// to need it: memory may still be short. Report what was stopped and why, and start it again only when asked." The
// session did exactly that: it asked the user to say "run the tests" once the PC had memory to spare, and sat idle for six
// hours. Deskbar's machine-busy hold never saw it: its two-minute averages stayed under the memory threshold, since the
// shortage Claude Code reacts to is a moment, not an average, so no pause was sent and no carry-on was ever due.
//
// Waiting reads the transcript and finds such a session, so the hold (BusyPause) can mark its task and send the asking the
// note waits for once memory has room (BusyPause.ReapCarryOnMessage, which carries ToldMarker). The rules:
//
//   * THE STOP: a main-chain user entry whose content is a string (a task-notification; a tool's result is a list, so a
//     grep that printed these words never counts) holding both "<status>killed</status>" and Claude Code's summary
//     "running low on memory". The latest one decides.
//   * STILL WAITING when nothing after that stop shows it ran again or was told to:
//       - no line carrying ToldMarker (Deskbar's own carry-on landed; it is read as the session's prompt);
//       - no main-chain assistant tool_use with "run_in_background": true (the session started a background command
//         again: the user told it to, or it chose to; either way it is not waiting for Deskbar).
//     Keep-warm rounds are left out first (KeepWarm.WithoutRounds): a round's ping is not the session working.
//   * ITS LAST TURN FINISHED: not cut off and not ended on an API error. A session in its turn is the caller's to leave
//     alone; one that died on an error is the keeper's.
//   * NOT IN A LOOP: a suite that itself fills the memory is stopped again every time it is run. From MaxStops stops in
//     LoopWindow on, Deskbar stops sending it back and the session's own ask stands, so Petre decides.
//
// A PURE CLASS: lines in, the verdict out; ClaudeSessions reads the transcript's tail and caches the answer per file state.
public static class MemoryReap
{
    /// <summary>The words Claude Code's task-notification summary carries when it stopped a command for low memory.</summary>
    public const string StopSummary = "running low on memory";

    /// <summary>
    /// Words every message of Deskbar's that sends the session back to the stopped command carries, so the transcript shows
    /// it was told (see the header). A record: changing it makes every session told before look untold again.
    /// </summary>
    public const string ToldMarker = "run again what Claude Code stopped for low memory";

    /// <summary>How many stops within LoopWindow end Deskbar's sending the session back (see the header).</summary>
    public const int MaxStops = 3;

    /// <summary>The window MaxStops counts stops in.</summary>
    public static readonly TimeSpan LoopWindow = TimeSpan.FromHours(12);

    /// <summary>
    /// When the session's latest low-memory stop happened, while the session still waits to run the command again and
    /// its last turn finished (see the header); None otherwise.
    /// </summary>
    public static Maybe<DateTimeOffset> Waiting(IReadOnlyList<string> transcriptLines, DateTimeOffset now)
    {
        var lines = KeepWarm.WithoutRounds(transcriptLines);
        var stops = lines
            .Select((line, index) => (Line: line, Index: index))
            .Where(item => item.Line.Contains(StopSummary, StringComparison.Ordinal))
            .Select(item => (At: StopAt(item.Line), item.Index))
            .Where(item => item.At.HasValue)
            .Select(item => (At: item.At.Value, item.Index))
            .ToList();
        if (stops.Count == 0) return Maybe<DateTimeOffset>.None;
        var latest = stops[^1];
        var after = lines.Skip(latest.Index + 1).ToList();
        var ranAgain = after.Any(line => line.Contains(ToldMarker, StringComparison.Ordinal) || StartsBackgroundCommand(line));
        var looping = stops.Count(stop => now - stop.At <= LoopWindow) >= MaxStops;
        return !ranAgain && !looping && !ClaudeTranscript.WasCutOff(lines) && ClaudeTranscript.LastTurnError(lines).HasNoValue
            ? latest.At
            : Maybe<DateTimeOffset>.None;
    }

    // A main-chain user entry whose content is the low-memory stop's task-notification: its moment. None for anything else.
    static Maybe<DateTimeOffset> StopAt(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "user"
                && !ClaudeTranscript.IsTrue(root, "isSidechain")
                && ClaudeTranscript.At(root, "message", "content") is { ValueKind: JsonValueKind.String } content
                && content.GetString() is { } text
                && text.Contains("<status>killed</status>", StringComparison.Ordinal)
                && text.Contains(StopSummary, StringComparison.Ordinal)
                    ? ClaudeTranscript.TimestampOf(root)
                    : Maybe<DateTimeOffset>.None;
        }
        catch (JsonException)
        {
            return Maybe<DateTimeOffset>.None;
        }
    }

    // A main-chain assistant entry calling a tool with "run_in_background": true (Bash's flag for a background command).
    static bool StartsBackgroundCommand(string line)
    {
        if (!line.Contains("run_in_background", StringComparison.Ordinal) || !line.Contains("\"assistant\"", StringComparison.Ordinal)) return false;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "assistant"
                && !ClaudeTranscript.IsTrue(root, "isSidechain")
                && ClaudeTranscript.At(root, "message", "content") is { ValueKind: JsonValueKind.Array } blocks
                && blocks.EnumerateArray().Any(block => block.ValueKind == JsonValueKind.Object
                    && block.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == "tool_use"
                    && ClaudeTranscript.At(block, "input", "run_in_background") is { ValueKind: JsonValueKind.True });
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
