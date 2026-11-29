using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A TASK NAMED BY ITS ID IN PLAIN TEXT, found so it can be drawn as a link (task 1789d0e3, Petre, with a screenshot of
// a session's reply in a task's chat: "should give me clickable links"). Sessions name other tasks the way every
// Deskbar message does, by the first eight characters of the id: "Deploy recipes Deskbar checks itself (30a1e404)".
// The briefing asks them to write [Deskbar task 30a1e404](https://deskbar.app/task#...) instead, but a reply written
// in a hurry, an older session's comment and Petre's own notes still carry the bare id, and an id he cannot click is a
// search he has to run by hand. So the markdown reader (MarkdownBlocks, in the app) passes its plain text through
// here, and every id that names a task on this board becomes a link that opens it.
//
// What counts as a mention:
//   * eight hex digits standing alone, or a whole GUID (36 characters with its four hyphens). Standing alone means no
//     letter, digit, hyphen, slash, backslash or # touching either end, and no ".x" right after it, so a commit hash's
//     first eight characters inside a longer hash, a piece of a GUID, a path segment (Deskbar's own folders are named
//     by task id: task-images\<id>\, claude-inbox\<id>.gen) and a URL's #fragment are never read as one. A full stop
//     ending a sentence is fine. Upper case is taken too, since TaskBoard.Find takes either.
//   * AND the board knows exactly one task by it (`resolve`, TaskBoard.Find in the app). That is the guard against
//     reading a date written as 20261129 or a short commit hash as a task: it would have to be the start of a real
//     task's id, and with a few thousand tasks among four billion prefixes that is as good as never. An id matching
//     two tasks, or none, stays the text it was.
//
// This only finds; the caller decides what a mention looks like and what a click does. Links and bare addresses never
// reach here: MarkdownBlocks hands in the plain text between its constructs, and a code span's text only to ask whether
// the whole span is one task's id (task 82a48eb6: `30a1e404` in backticks is a link too, a longer span stays code).
public static class TaskMentions
{
    // A whole GUID first, so its first eight characters are not taken as a short id with the rest left over; then
    // eight hex digits. The lookarounds are the "standing alone" rule above.
    static readonly Regex Mention = new(
        @"(?<![0-9A-Za-z/\\#\-])(?:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{8})(?![0-9A-Za-z/\\#\-]|\.\w)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>One task named in a text: where its id stands (Start, Length) and the task the board knows by it.</summary>
    public sealed record Found(int Start, int Length, TaskItem Task);

    /// <summary>
    /// Every id in <paramref name="text"/> that names exactly one task, in order. <paramref name="resolve"/> is asked for
    /// each candidate (an eight-digit prefix or a whole id) and answers with the one task it names, or None.
    /// </summary>
    public static IReadOnlyList<Found> In(string text, Func<string, Maybe<TaskItem>> resolve) =>
        string.IsNullOrEmpty(text)
            ? []
            : Mention.Matches(text)
                .Select(match => resolve(match.Value).Map(task => new Found(match.Index, match.Length, task)))
                .Where(found => found.HasValue)
                .Select(found => found.Value)
                .ToArray();

    /// <summary>The resolver a board gives: the one task an id or eight-digit prefix names, None when it names none or several.</summary>
    public static Func<string, Maybe<TaskItem>> On(TaskBoard board) =>
        id => board.Find(id) is { IsSuccess: true } found ? found.Value : Maybe<TaskItem>.None;
}
