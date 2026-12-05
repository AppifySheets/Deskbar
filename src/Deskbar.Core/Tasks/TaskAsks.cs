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
// A command whose heredoc only MENTIONS `task ask` would count too; the handler's second check (the session's task is
// waiting on the user with a question) keeps that from saying anything unless a question really is open, and then
// "end your turn" is the right advice anyway.
public static class TaskAsks
{
    static readonly Regex Ask = new(@"\btask\s+ask\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Whether a session's shell command runs `task ask` (see the header); false when there is no command.</summary>
    public static bool In(Maybe<string> command) => command.HasValue && Ask.IsMatch(command.Value);
}
