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
//         again: the user told it to, or it chose to; either way it is not waiting for Deskbar);
//       - no main-chain tool_use whose command is the stopped one's, word for word, in the foreground too (found through
//         the notification's <tool-use-id>; review of the branch: after its second stop the measured session checked
//         the memory itself and ran the suite in the foreground). A rerun split into other commands is not seen, and
//         gets one needless "run it again", which its words let the session answer by carrying on. Any other command
//         after the stop does not count: the measured session's first reply to the stop ran `deskbar.cmd task ask`.
//     Keep-warm rounds are left out first (KeepWarm.WithoutRounds): a round's ping is not the session working.
//     Petre's own comment after the stop settles nothing either: on 2026-12-04 he asked "what's the question?", the
//     session explained, and it went on waiting.
//   * ITS LAST TURN FINISHED: not cut off and not ended on an API error. A session in its turn is the caller's to leave
//     alone; one that died on an error is the keeper's.
//   * NOT IN A LOOP: a suite that itself fills the memory is stopped again every time it is run. From MaxStops stops in
//     LoopWindow on, Deskbar stops sending it back and the session's own ask stands, so Petre decides.
//   * NOT FOR GOOD: a stop older than MaxWait is no longer waited on (review of the branch). While a task carries the
//     line, the keeper and the stalled rules leave it alone and keep-warm pings it, and a memory average that sits
//     between the release and the busy threshold for hours never counts as room; past MaxWait the line goes and the
//     task is back with those rules and the session's own ask.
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

    /// <summary>How long after a stop Deskbar still waits for room to send the session back (see the header).</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromHours(4);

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
            .Select(item => (Stop: StopOf(item.Line), item.Index))
            .Where(item => item.Stop.HasValue)
            .Select(item => (item.Stop.Value.At, item.Stop.Value.ToolUseId, item.Index))
            .ToList();
        if (stops.Count == 0) return Maybe<DateTimeOffset>.None;
        var latest = stops[^1];
        var after = lines.Skip(latest.Index + 1).ToList();
        // The stopped command's own text, through the notification's tool-use id (none when the call is out of the tail).
        var stopped = latest.ToolUseId
            .Bind(id => lines.Take(latest.Index).Select(line => CommandsOf(line).TryFirst(call => call.Id == id)).LastOrDefault(call => call.HasValue))
            .Map(call => call.Command);
        var ranAgain = after.Any(line => line.Contains(ToldMarker, StringComparison.Ordinal)
            || CommandsOf(line).Any(call => call.Background || stopped.Map(command => command == call.Command).GetValueOrDefault(false)));
        var looping = stops.Count(stop => now - stop.At <= LoopWindow) >= MaxStops;
        return !ranAgain && !looping && now - latest.At <= MaxWait
            && !ClaudeTranscript.WasCutOff(lines) && ClaudeTranscript.LastTurnError(lines).HasNoValue
                ? latest.At
                : Maybe<DateTimeOffset>.None;
    }

    // The <tool-use-id> a stop's notification text names: the call that started the command. Read from the parsed text,
    // never the raw line, where a writer may have escaped the angle brackets.
    static Maybe<string> ToolUseIdOf(string text)
    {
        const string open = "<tool-use-id>", close = "</tool-use-id>";
        var start = text.IndexOf(open, StringComparison.Ordinal);
        var end = start < 0 ? -1 : text.IndexOf(close, start, StringComparison.Ordinal);
        return start < 0 || end < 0 ? Maybe<string>.None : text[(start + open.Length)..end].Trim();
    }

    // One tool call that runs a command: its id, its command text (trimmed) and whether it runs in the background.
    sealed record CommandCall(string Id, string Command, bool Background);

    // A low-memory stop: its moment and the tool-use id of the call it stopped.
    sealed record StopSign(DateTimeOffset At, Maybe<string> ToolUseId);

    // A main-chain user entry whose content is the low-memory stop's task-notification: the stop. None for anything else.
    static Maybe<StopSign> StopOf(string line)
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
                    ? ClaudeTranscript.TimestampOf(root).Map(at => new StopSign(at, ToolUseIdOf(text)))
                    : Maybe<StopSign>.None;
        }
        catch (JsonException)
        {
            return Maybe<StopSign>.None;
        }
    }

    // The command calls of a main-chain assistant entry: every tool_use whose input has a "command" string (Bash and
    // PowerShell), with "run_in_background": true as the background flag. Nothing for any other line.
    static IReadOnlyList<CommandCall> CommandsOf(string line)
    {
        if (!line.Contains("\"command\"", StringComparison.Ordinal) || !line.Contains("\"assistant\"", StringComparison.Ordinal)) return [];
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "assistant"
                && !ClaudeTranscript.IsTrue(root, "isSidechain")
                && ClaudeTranscript.At(root, "message", "content") is { ValueKind: JsonValueKind.Array } blocks
                    ? blocks.EnumerateArray()
                        .Where(block => block.ValueKind == JsonValueKind.Object
                            && block.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == "tool_use"
                            && block.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                            && ClaudeTranscript.At(block, "input", "command") is { ValueKind: JsonValueKind.String })
                        .Select(block => new CommandCall(block.GetProperty("id").GetString()!,
                            ClaudeTranscript.At(block, "input", "command")!.Value.GetString()!.Trim(),
                            ClaudeTranscript.At(block, "input", "run_in_background") is { ValueKind: JsonValueKind.True }))
                        .ToList()
                    : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
