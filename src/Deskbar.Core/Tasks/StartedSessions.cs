using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A SESSION ANOTHER SESSION STARTS IS THAT SESSION'S HELPER (Deskbar task 2cac9192, 2026-12-12). The idle compaction
// trial's session (task f8d3d1d9) ran `claude --bg --name idle-probe-a ...` and `... idle-probe-b ...` in the repo folder.
// Two minutes later the keeper adopted each as a task of its own (SessionKeeper.Adoptable, task a1ebbf15's "every
// background claude goes on the tasks"), kept them warm, asked each at 14:44 whether it waited on Petre (which woke the
// probes and spoiled the trial), got no answer and handed both to Petre under "Went quiet". He had never heard of them:
// "these sessions should be handled by deskbar automatically". He picked option A of three:
//   * the started session becomes a SUBTASK of the starter's task (one level, as `task subtask` makes it, so a starter
//     that is itself a subtask gets a sibling), Claude's, marked as a helper (TaskItem.StartedBy);
//   * Deskbar never writes into a helper's session on its own: no keep-warm, no resume, no compaction, no stalled ask,
//     no hand-back, no Stop nudge and no prompt line (each road checks TaskItem.IsHelper);
//   * it closes by itself once its session ends, and the parent's done waits for it like any unfinished subtask
//     (TaskBoard.WaitsForSubtasks), so the starter has to stop what it started.
//
// HOW DESKBAR LEARNS WHO STARTED IT. The PostToolUse hook already reads a session's `gh pr create` (TaskPullRequests);
// the same entry, with its own `if` filter (ClaudeHooks.CreatingCommands), reads a `claude --bg` command and the line
// `claude --bg` prints, "backgrounded · <short id> · <name>" (measured 2026-11-27, ClaudeStart.NameArgument; ClaudeAgents
// reads the same line for Deskbar's own starts). Started reads both; TaskService keeps each short id for a while
// (TaskService.SessionsStarted) and makes the helper task when the started session first shows up: through its own next
// hook (measured on the probes: its SessionStart came 0.4 s BEFORE the starter's PostToolUse, its first prompt 1.4 s
// after) or the keeper's adoption step, whichever comes first.
public static partial class StartedSessions
{
    /// <summary>A session a `claude --bg` command started: its short id (the session id's first eight characters) and the
    /// name it printed, empty when it printed none.</summary>
    public sealed record Started(string ShortId, string Name);

    /// <summary>
    /// The sessions a shell command started: one per "backgrounded · id · name" line in its output when the command runs
    /// `claude` with `--bg` and without `--resume` or `--continue` (a resume brings back a session that has its task
    /// already); none for any other command. The hook's `if` filter is best effort (Claude Code runs every entry when it
    /// cannot split a command), so the command is checked again here.
    /// </summary>
    public static IReadOnlyList<Started> In(Maybe<string> command, string output) =>
        command.HasValue && Starts(command.Value)
            ? Backgrounded().Matches(output)
                .Select(match => new Started(match.Groups["id"].Value.ToLowerInvariant(), NameOf(match.Groups["rest"].Value)))
                .DistinctBy(started => started.ShortId)
                .ToArray()
            : [];

    // Whether some command of the line runs claude with --bg and no resume: each piece between separators (; & | and a
    // newline) is read on its own, so `cd x && claude --bg "..."` counts and `claude --bg --resume abc` does not. The
    // program may be named by a path or with .exe ("$HOME/.local/bin/claude.exe", PowerShell's `& claude`).
    static bool Starts(string command) =>
        Pieces().Split(command).Any(piece =>
            Claude().IsMatch(piece) && Background().IsMatch(piece) && !Resume().IsMatch(piece));

    // What follows the id on its line, without the separator before the name: "·" normally, "Â·" when the output was
    // decoded with the wrong code page (ClaudeCli), so both are trimmed as characters.
    static string NameOf(string rest) => rest.Trim().TrimStart('·', 'Â', ' ', '\t').Trim();

    [GeneratedRegex(@"[;&|\n]+")]
    private static partial Regex Pieces();

    // claude as the piece's program: at its start, after a path, an opening bracket or PowerShell's call operator.
    [GeneratedRegex(@"^\s*[({]?\s*(?:\S*[\\/])?[""']?claude(?:\.exe)?[""']?(?=\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Claude();

    [GeneratedRegex(@"(?<=\s)--bg(?=\s|=|$)")]
    private static partial Regex Background();

    [GeneratedRegex(@"(?<=\s)(?:--resume|-r|--continue|-c)(?=\s|=|$)")]
    private static partial Regex Resume();

    // The line `claude --bg` prints. Any run of non-hex characters between the word and the id, as ClaudeAgents reads it,
    // and the id ends where the hex digits do rather than at a word boundary: a mis-decoded "Â" right after it is a letter.
    [GeneratedRegex(@"backgrounded[^0-9a-f\n]+(?<id>[0-9a-f]{8})(?![0-9a-z])(?<rest>[^\n]*)", RegexOptions.IgnoreCase)]
    private static partial Regex Backgrounded();
}
