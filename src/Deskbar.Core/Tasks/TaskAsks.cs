using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHICH SHELL COMMAND ASKED THE USER (task 283c3505). Deskbar's PostToolUse hook runs for a Bash or PowerShell command
// that matches `*task ask*` (ClaudeHooks in the app) and then tells the session to end its turn without a closing report
// (RemoteControl.AskEndsTurn, RemoteControl.EndTurnText). The hook's `if` filter is best effort, as it is for
// `gh pr create` (TaskPullRequests): Claude Code runs the hook anyway when it cannot split a command, which a heredoc,
// the way sessions pass a question's text, often makes it. So the handler checks the command again here.
//
// Sessions call the shim many ways: `deskbar.cmd task ask - ...`, `"$APPDATA/Deskbar/deskbar.cmd" task ask ...`,
// `"$D" task ask - --session $S <<'EOF' >/dev/null` with the path in a variable, `& "$env:APPDATA\Deskbar\deskbar.cmd"
// task ask ...` in PowerShell, `deskbar task ask` on a Store machine. What they share is the two words `task ask`, so
// that is what counts, with `--again` and `--deploy` alike (each is an ask). Words such as "task asks" or "taskask" do not.
// A command that only MENTIONS `task ask` (a grep, a commit message, a heredoc's text) counts too, so the words alone
// decide nothing: the handler also needs a question asked just now (Fresh), which a mention never makes.
public static class TaskAsks
{
    static readonly Regex Ask = new(@"\btask\s+ask\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// How recent a question must be for the hook to treat it as the command's own ask. The hook runs the moment the
    /// command ends, so a real ask is seconds old; two minutes leaves room for a compound command that does more after
    /// asking (a status line, an echo), and is far shorter than the gap before a session greps or commits mid-work.
    /// </summary>
    public static readonly TimeSpan AskJustNow = TimeSpan.FromMinutes(2);

    /// <summary>Whether a session's shell command runs `task ask` (see the header); false when there is no command.</summary>
    public static bool In(Maybe<string> command) => command.HasValue && Ask.IsMatch(command.Value);

    /// <summary>
    /// Whether the task's question was asked within <see cref="AskJustNow"/> of <paramref name="now"/>: the later of its
    /// Raised (an ask moves it to the ask's time, TaskBoard.Ask) and its newest question bubble. A refused ask moves
    /// neither, so the question it failed to replace stays as old as it was.
    /// </summary>
    public static bool Fresh(TaskItem task, DateTimeOffset now) =>
        new[] { task.Raised }.Concat(task.Comments.Where(c => c.Asks).Select(c => c.At)).Max() is var asked
        && asked <= now && now - asked <= AskJustNow;
}
