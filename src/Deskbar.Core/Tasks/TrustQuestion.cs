using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE FOLDER TRUST QUESTION, ASKED ON THE TASK (Deskbar task 9b507251).
//
// A task's start on this PC in a folder Claude Code does not trust is refused at once: `claude --bg` (and `--resume`)
// answers "Workspace not trusted. Run `claude` in <folder> once and accept the trust prompt, then retry." and starts
// nothing (measured with CLI 2.1.347; no session ever waits on the trust prompt, unlike the MCP servers' question). Until
// now that refusal opened a Windows message box offering a terminal where Petre could answer the prompt himself
// (ClaudeTaskActions.TaskTrustQuestion). Petre chose to ask it on the task instead, as Deskbar, with two buttons:
//
//   Yes, I trust this folder   Deskbar writes the folder's trust into Claude Code's file, as the terminal's prompt would,
//                              and starts the task again in it;
//   No                         nothing is written and the task stays unstarted.
//
// Deskbar's rule is that it trusts only folders Petre picked; the Yes is that pick, for the folder the question names.
//
// As with McpQuestion, the click is caught before it becomes a comment (TasksBoard's deskbarAnswer), and the question is
// known by its own opening and buttons, not by a stored mark, so a restart of Deskbar still recognises it. The folder is
// the question's second line on its own (FolderOf), so the answer needs nothing remembered either.
public static class TrustQuestion
{
    /// <summary>The first button: trust the folder and start the task again.</summary>
    public const string TrustOption = "Yes, I trust this folder";

    /// <summary>The second button: leave the folder untrusted and the task unstarted.</summary>
    public const string NoOption = "No";

    /// <summary>Both buttons, the trust first.</summary>
    public static IReadOnlyList<string> Options => [TrustOption, NoOption];

    // How the question opens; Asks checks it. The folder follows on a line of its own.
    public const string Opening = "Claude Code does not trust the folder this task starts in:";

    /// <summary>
    /// The question for a start refused in <paramref name="folder"/>: the folder on its own line, Claude's own words, then
    /// what each button does.
    /// </summary>
    public static string Text(string folder, string error) =>
        $"{Opening}\n{folder}\n\n{error}\n\nDo you trust this folder? Claude can read, change and run files in it. "
        + "Yes marks it trusted for Claude Code, as its own trust prompt would, and starts the task again. No leaves the task unstarted.";

    /// <summary>Whether the question the task waits on now is this one, with its two buttons.</summary>
    public static bool Asks(TaskItem task) =>
        task is { IsOpen: true, Status: TaskStatus.WaitingOnYou, Question.HasValue: true }
        && task.Question.Value.StartsWith(Opening, StringComparison.Ordinal)
        && task.QuestionOptions is [TrustOption, NoOption];

    /// <summary>The folder the question asks about (its second line); none when the task does not ask it.</summary>
    public static Maybe<string> FolderOf(TaskItem task) =>
        Asks(task) && task.Question.Value.Split('\n') is [_, var folder, ..] && folder.Trim().Length > 0
            ? folder.Trim()
            : Maybe<string>.None;

    /// <summary>
    /// What a click on <paramref name="option"/> chose (true: trust it), when the task waits on this question; none for any
    /// other question or words, which go on as the person's comment.
    /// </summary>
    public static Maybe<bool> Chosen(TaskItem task, string option) =>
        !Asks(task) ? Maybe<bool>.None
        : option == TrustOption ? true
        : option == NoOption ? false
        : Maybe<bool>.None;

    /// <summary>Deskbar's line once the trust is chosen; the start that follows says the rest in the thread.</summary>
    public static string Trusted(string folder) => $"You trusted {folder}. Deskbar marked it trusted for Claude Code and starts the task again.";

    /// <summary>Deskbar's line once the trust is refused.</summary>
    public const string Declined = "You did not trust the folder, so the task stays unstarted.";
}
