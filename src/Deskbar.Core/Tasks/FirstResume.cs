using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE FIRST RESUME OF A SESSION CLAUDE CODE HAS NO BACKGROUND JOB OF HERE (Deskbar task 512f8981).
//
// A bare `claude --bg --resume <id>` keeps a session's model, 400K window and settings because the daemon saved them when it
// started the session (respawnFlags in ~/.claude/jobs/<short id>/state.json, ClaudeStart.AutoCompact). A session that
// never ran in the background on this machine has no such job: one moved here from a server, or one the user ran in a
// terminal or VS Code. Its bare resume makes the job, and saves the machine's default model in it, not the session's.
//
// What that cost on 2026-12-20: d7ae2772 ran on Sonnet on a server and moved to this PC at 15:01. Its first turns here
// stayed on Sonnet, so nothing showed; the keep-warm round at 15:57 resumed it again, came up on Opus from the saved
// options, missed the cache and wrote 186K tokens.
//
// Measured on 2026-12-21 with claude 2.1.353, on Haiku sessions made by `claude -p` (no job), user settings on Opus:
//   * bare resume: the turn ran on claude-haiku-5-5, state.json got only `--model claude-opus-5-5`; after a stop the
//     next bare resume ran on claude-opus-5-5, read 18K of the shared prefix and wrote the other 63K again.
//   * resume with `--model haiku --autocompact 400000`: the session kept its id, and state.json got both options.
// So flags fork a session only when its job is known here (SessionMove.KnownJobResume has that half), and a session with
// no job is resumed with a task session's options and the model it last ran on. Later resumes are bare again.
public static class FirstResume
{
    /// <summary>
    /// The model the session last ran on: its newest billed call's, compactions passed over (unlike
    /// <see cref="ResumeCompaction.LastCall"/>, because a compaction changes the size of a conversation, not its model).
    /// None when no line holds a billed call.
    /// </summary>
    public static Maybe<string> ModelOf(IReadOnlyList<string> lines) =>
        lines.Reverse().Select(ClaudeUsage.CallOf).FirstOrDefault(call => call.HasValue).Map(call => call.Model);

    /// <summary>The file whose presence says Claude Code has a background job of the session, with its saved options.</summary>
    public static string JobFile(string claudeHome, string sessionId) =>
        Path.Combine(claudeHome, "jobs", sessionId[..Math.Min(8, sessionId.Length)], "state.json");

    /// <summary>
    /// The options a background task session starts with, for a resume that has none saved to come back with:
    /// <paramref name="model"/>, the 400K window, the settings layer and the bypass mode in the cycle.
    /// </summary>
    public static IReadOnlyList<string> Options(string model) =>
        ["--model", model, .. ClaudeStart.AutoCompact, "--settings", ClaudeStart.TaskSettings, ClaudeStart.BypassInCycle];

    /// <summary>The bare resume <paramref name="bare"/> (<c>--bg ...</c>) with <see cref="Options"/> after its <c>--bg</c>.</summary>
    public static IReadOnlyList<string> WithOptions(IReadOnlyList<string> bare, string model) =>
        [bare[0], .. Options(model), .. bare.Skip(1)];
}
