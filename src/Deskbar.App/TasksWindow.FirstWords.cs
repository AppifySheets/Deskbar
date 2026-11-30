using System.Windows;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE USER'S OWN WORDS AS A TASK'S FIRST MESSAGE (task e487e2e6; the user: "I want to see my message as first message in
// the chat"). He starts a session by typing his whole request as the task's title; the session then renames the task to a
// few words, and TaskBoard.Rename keeps the title it replaced in TaskItem.FirstWords. The page draws it here, as a bubble
// like a comment marked `you` (CommentOf, the same markdown and the same guard), as the FIRST thing in its body, above the
// description and pictures.
//
// It is not part of the stream: the stream folds everything past its 60th item (ClaudeChatStream.MaxDrawn), and these
// words must be on top whatever the chat's length. It is not read from the transcript either, which Deskbar only reads
// (docs/claude/decisions.md, "A task's Inbox page reads the session's transcript, and only reads it"): the words come from
// the task's own title at rename time. Its time is the task's creation time, when he typed it.
public partial class TasksWindow
{
    /// <summary>The Tag of the first-words bubble, for the tests.</summary>
    internal const string FirstWordsTag = "first-words";

    // The bubble, or null for a task whose title was never replaced. Drawn in the Inbox's colours like the thread under it
    // (ChatThread.Using). No Edit and no Settle: Guid.Empty names no comment of the board's (CommentOf).
    UIElement? FirstWordsBubble(TaskRowView row)
    {
        if (row.FirstWords.Length == 0) return null;
        var at = row.Created.ToLocalTime();
        var view = new TaskCommentView(Guid.Empty, "you", false, at.ToString("d MMM HH:mm"), row.FirstWords)
        {
            Who = CommentAuthor.You,
            Time = at.ToString("HH:mm"),
            FullWhen = at.ToString("d MMM yyyy HH:mm"),
            At = row.Created,
        };
        UIElement bubble;
        using (ChatThread.Using(ChatThread.InboxLook)) bubble = CommentOf(view, row.Id);
        if (bubble is FrameworkElement element)
        {
            element.Tag = FirstWordsTag;
            element.Margin = new Thickness(0, 0, 0, 8);
        }
        return bubble;
    }
}
