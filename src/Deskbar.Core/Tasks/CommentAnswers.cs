using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHICH SHELL COMMAND COMMENTED ON THE TASK. Deskbar's PostToolUse hook runs for a command that matches `*task comment*`
// (ClaudeHooks in the app) and then tells the session that its answer belongs in its closing reply
// (RemoteControl.CommentAnswersOnce). As with TaskAsks, the filter is best effort and a command that only mentions the
// words counts too, so the handler also needs a comment the session wrote just now.
public static class CommentAnswers
{
    // Not comment-settle or comment-edit: those post nothing, and settle is what the hook itself asks for.
    static readonly Regex Comment = new(@"\btask\s+comment(?![-\w])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Whether a session's shell command runs `task comment`; false when there is no command.</summary>
    public static bool In(Maybe<string> command) => command.HasValue && Comment.IsMatch(command.Value);

    /// <summary>
    /// The newest comment <paramref name="session"/> put on the task within <see cref="TaskAsks.AskJustNow"/> of
    /// <paramref name="now"/> that is still unsettled and is no question; none otherwise.
    /// </summary>
    public static Maybe<TaskComment> JustWritten(TaskItem task, string session, DateTimeOffset now) =>
        task.Comments
            .Where(c => c.SessionId.GetValueOrDefault() == session && !c.Asks && c.Settled.HasNoValue
                && c.At <= now && now - c.At <= TaskAsks.AskJustNow)
            .OrderBy(c => c.At)
            .TryLast();
}
