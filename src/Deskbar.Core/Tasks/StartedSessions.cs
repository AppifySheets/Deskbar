using System.Collections.Immutable;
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
    // THE COMMAND IS READ AS WORDS, NOT AS TEXT (review of the branch): a prompt that says "dotnet build -c Release" must
    // not be taken for -c (continue), one that only mentions --bg starts nothing, and a `;` or `&&` inside a quoted prompt
    // is no separator. So the line is split into tokens first (Tokens: a quoted string, a run of separators, or a word),
    // then into commands at the separators. In each command, after any `VAR=value` assignments, the first token is the
    // program, quoted or not; only the unquoted words after it count as flags.
    static bool Starts(string command) =>
        Commands(Tokens().Matches(command).Select(match => match.Value).ToArray())
            .Any(words => words.SkipWhile(Assignment).ToArray() is [var program, .. var rest]
                && IsClaude(program)
                && rest.Where(word => !IsQuoted(word)).ToArray() is var flags
                && flags.Any(flag => flag == "--bg" || flag.StartsWith("--bg=", StringComparison.Ordinal))
                && !flags.Any(flag => ResumeFlags.Contains(flag) || flag.StartsWith("--resume=", StringComparison.Ordinal)));

    static readonly IReadOnlySet<string> ResumeFlags = new HashSet<string>(["--resume", "-r", "--continue", "-c"]);

    // The tokens between separators, one array per command.
    static IEnumerable<string[]> Commands(IReadOnlyList<string> tokens) =>
        tokens.Aggregate(ImmutableList.Create(ImmutableList<string>.Empty), (commands, token) => Separator().IsMatch(token)
            ? commands.Add(ImmutableList<string>.Empty)
            : commands.SetItem(commands.Count - 1, commands[^1].Add(token)))
            .Select(words => words.ToArray());

    static bool Assignment(string word) => !IsQuoted(word) && EnvAssignment().IsMatch(word);

    static bool IsQuoted(string word) => word.Length > 0 && word[0] is '"' or '\'';

    // claude by name, with or without a path, .exe or quotes, and PowerShell's call operator or a bracket glued in front.
    static bool IsClaude(string program) =>
        program.Trim('"', '\'').TrimStart('(', '{').Split('\\', '/')[^1] is var name
        && (name.Equals("claude", StringComparison.OrdinalIgnoreCase) || name.Equals("claude.exe", StringComparison.OrdinalIgnoreCase));

    // What follows the id on its line, without the separator before the name: "·" normally, "Â·" when the output was
    // decoded with the wrong code page (ClaudeCli), so both are trimmed as characters.
    static string NameOf(string rest) => rest.Trim().TrimStart('·', 'Â', ' ', '\t').Trim();

    // A double-quoted string (backslash escapes kept inside), a single-quoted one, a run of separators (; & | and a
    // newline), or a word: anything else up to a space or separator, quoted parts glued to it included (--name="a b").
    [GeneratedRegex(@"""(?:[^""\\]|\\.)*""?|'[^']*'?|[;&|\n]+|(?:[^\s;&|""']|""(?:[^""\\]|\\.)*""|'[^']*')+")]
    private static partial Regex Tokens();

    [GeneratedRegex(@"^[;&|\n]+$")]
    private static partial Regex Separator();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*=")]
    private static partial Regex EnvAssignment();

    // The line `claude --bg` prints. Any run of non-hex characters between the word and the id, as ClaudeAgents reads it,
    // and the id ends where the hex digits do rather than at a word boundary: a mis-decoded "Â" right after it is a letter.
    [GeneratedRegex(@"backgrounded[^0-9a-f\n]+(?<id>[0-9a-f]{8})(?![0-9a-z])(?<rest>[^\n]*)", RegexOptions.IgnoreCase)]
    private static partial Regex Backgrounded();
}
