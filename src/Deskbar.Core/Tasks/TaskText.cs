using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>
/// THE TEXT A TASK IS MADE FROM, SPLIT INTO ITS TITLE AND ITS DESCRIPTION (Deskbar task b329f56a). The user, 2026-11-30,
/// about a subtask a session made: "don't create tasks with such long titles. put bulk of the message as a message, not
/// as a title". `task new -`, `task later -`, `task subtask -` and `task add -` took everything on stdin as the title
/// (TaskBoard.CleanTitle only trims), so a session that wrote a title, a blank line and its brief got the whole brief as
/// the title: the list held titles of 400 to 1650 characters, in every workspace.
///
/// So the first line that is not blank is the title, and whatever follows it is the description, blank lines around it
/// dropped. A one-line text is a title and nothing else, as before. The split is made on every form a pipe caller makes
/// a task with (the four above); the user's own add box in the tasks panel does not come through here and keeps its
/// lines in the title as it always has.
///
/// A SESSION'S TITLE IS ALSO KEPT SHORT (<see cref="ForSession"/>): one over <see cref="SessionTitleLimit"/> characters
/// is refused with a message that says where the rest goes, so the session tries again with a short first line rather
/// than having its title cut somewhere in the middle of a sentence. The script form of `task add` (no --session) is a
/// person's script and is not limited, nor is the user's add box.
/// </summary>
public sealed record TaskText(string Title, string Description)
{
    /// <summary>
    /// The most characters a session's title may have. 80, not the 60 a status line is held to: a title names the work
    /// in a few words, but a repository's or a document's name in it can run long, and the refusal should catch a brief
    /// put on the title line, not a long name.
    /// </summary>
    public const int SessionTitleLimit = 80;

    static readonly string[] LineBreaks = ["\r\n", "\n", "\r"];

    /// <summary>
    /// The title (the first line that is not blank, trimmed) and the description (every line after it, with the blank
    /// lines before and after dropped, as TaskBoard.Describe trims a description). An empty or blank text
    /// gives an empty title, which the board refuses as it always has ("A task needs a title").
    /// </summary>
    public static TaskText Parse(string text) =>
        (text ?? "").Split(LineBreaks, StringSplitOptions.None)
            .SkipWhile(string.IsNullOrWhiteSpace)
            .ToArray() is var lines && lines.Length > 0
            ? new TaskText(lines[0].Trim(), string.Join("\n", lines.Skip(1)).Trim())
            : new TaskText("", "");

    /// <summary>
    /// <see cref="Parse"/>, refusing a title over <see cref="SessionTitleLimit"/> characters with a message that tells the
    /// session how to write it instead: a few words on the first line, the brief below a blank line.
    /// </summary>
    public static Result<TaskText> ForSession(string text) =>
        Parse(text) is var split && split.Title.Length > SessionTitleLimit
            ? Result.Failure<TaskText>(TooLong(split.Title.Length))
            : Result.Success(split);

    /// <summary>
    /// THE TITLE `task rename` TAKES THROUGH THE PIPE (Deskbar-reports #74). Rename kept everything on stdin as the title,
    /// so a session that wrote a title, a blank line and a brief, as the briefing tells it to for `task new`, got all of
    /// it, newlines included, as a 700-character title. Rename does not split the brief off into the description the way
    /// `task new` does, because it would overwrite a description already there without being asked to. It refuses
    /// instead, changing nothing, and says where the rest goes: `task describe`, which is the form that replaces a
    /// description on purpose. A one-line title over <see cref="SessionTitleLimit"/> is refused as `task new` refuses it.
    /// The tasks panel's own rename box does not come through here and keeps its own rules.
    /// </summary>
    public static Result<string> ForRename(string text, string id) =>
        Parse(text) switch
        {
            { Description.Length: > 0 } split => Result.Failure<string>(
                $"task rename takes a title only, one line, and this text has lines below its first. Rename with the first line (\"{Shortened(split.Title)}\"), "
                + $"and put the rest in with task describe {id} - (it replaces the task's description)."),
            { Title.Length: > SessionTitleLimit } split => Result.Failure<string>(
                $"A task's title is at most {SessionTitleLimit} characters, and this one is {split.Title.Length}. "
                + $"Rename with a few words naming the work, and put the detail in with task describe {id} -."),
            var split => Result.Success(split.Title),
        };

    // The refusal quotes the first line so the session sees what it would rename to; a long one is cut, not echoed whole.
    static string Shortened(string title) => title.Length > SessionTitleLimit ? title[..SessionTitleLimit] + "..." : title;

    /// <summary>The refusal of a long session title, its length named so the session can see how far over it is.</summary>
    public static string TooLong(int length) =>
        $"A task's title from a session is at most {SessionTitleLimit} characters, and this one is {length}. "
        + "Put a few words naming the work on the first line, in plain words with no slash command in front, "
        + "then a blank line, then the brief: the lines below the title become the task's description.";
}
