using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// A TASK'S PAGE KEEPS THE COMMENTS THAT DID NOT CHANGE (Deskbar task dba70eed, "Task page blinks on every redraw"). Every
// change to what the page's redraw signature reads (the task's status line, Claude's turn starting or ending, a pull
// request's checks, a comment landing, and any line of the list under the page as well) drew the whole page again, and
// with it a new element for every bubble of the chat, the question's card and its answer buttons included. Right after
// an ask those redraws come in a burst, and the card under the pointer was rebuilt each time: its text box laid out again
// over a pass or two (CommentOf folds a long one on LayoutUpdated), its pictures read again, its buttons lost their hover.
// That read as blinking (and, until Deskbar #1524, ate the clicks on its answers).
//
// So each comment's element on the page's own chat is kept, in the spirit of the List's kept lines
// (TasksWindow.LineReuse.cs): under a key spelling out everything CommentOf draws it from (CommentDrawKey), and handed back
// when the key is unchanged. A redraw that did not touch a comment leaves its bubble, its card and its buttons the same
// objects, with their layout, their hover and their pictures. The chat's stream (ChatStreamPanel) already keeps its own
// children in place when it is given the same element (Reconcile); the plain thread and the unread list under the working
// line are rebuilt containers, and the kept element simply moves into the new one in the same frame. What the drawing wrote
// into the window's registries is written again (Record's writes, as for a kept line), and so are the answers' place keys
// (answersDrawn), so the answer guard of Deskbar #1524 sees a kept answer as the same answer in the same place and takes
// its click at once.
//
// The rest of the page (the frame, the header, the docked box and cards, the description) is still drawn afresh at every
// redraw: those read too many things to key safely, and they are not what blinked under the pointer.
//
// WHEN NOTHING IS KEPT: while a title is renamed, a comment edited, a link picked or a subtask added (the window then holds
// fields into elements that only a fresh draw sets), exactly as the List's lines; a block that drew a picture it could not
// read yet (LineBlock.Keepable); and any comment drawn outside the page's own thread (a subtask's thread on the page, a
// List line's thread, the manager's page).
public partial class TasksWindow
{
    // The comments of the page's chat as last drawn, by comment id, and the ones the draw under way has drawn so far.
    Dictionary<Guid, LineBlock> keptComments = [];
    Dictionary<Guid, LineBlock>? commentsDrawing;

    // The tasks a comment's text can mention, by id and title, as the page draw began: a mention is drawn as a link to the
    // task with its title for a tooltip (MarkdownBlocks.TaskLinkOf), so a task created, renamed or gone redraws the comments.
    string pageTaskNames = "";

    /// <summary>For the tests: how many comments the last page draw built, and how many it kept.</summary>
    internal int CommentsBuilt { get; private set; }

    internal int CommentsKept { get; private set; }

    // A page draw begins and ends its comments (DrawInboxPage around PageBody): the kept ones not drawn again are let go.
    void BeginPageComments()
    {
        commentsDrawing = [];
        pageTaskNames = latest is { } view ? string.Join('\u0003', AllRows(view).Select(r => $"{r.Id}{r.Title}")) : "";
        CommentsBuilt = 0;
        CommentsKept = 0;
    }

    void EndPageComments()
    {
        keptComments = commentsDrawing is { } drawn && PageKeepsComments ? drawn : [];
        commentsDrawing = null;
    }

    // Leaving a page (back to the list, another page) lets go of its comments.
    void ForgetPageComments()
    {
        keptComments = [];
        commentsDrawing = null;
    }

    // The window holds no field into a drawn element that only a fresh draw sets (as DrawList's `reusable`).
    bool PageKeepsComments => renaming is null && editingComment is null && linking is null && subtaskUnder is null;

    // The kind of element a comment is drawn as on the page (ChatStreamFor's DrawnInTime): a bubble, the live question's
    // card, or a past question's card.
    internal enum CommentLook { Bubble, LiveCard, PastCard }

    // A comment of the page's own chat: the element kept from the last draw when nothing it is drawn from changed, else the
    // one `draw` builds. Outside a page draw, or for a comment with no id of its own, simply drawn. `inStream`: the element
    // goes into the chat's stream, which takes its own children back in place; anywhere else it is first taken out of
    // whatever held it, as an element has one parent.
    UIElement KeptComment(TaskRowView row, TaskCommentView comment, CommentLook look, bool inStream, Func<UIElement> draw)
    {
        if (commentsDrawing is not { } drawing || inboxPage != row.Id || !threadOnPage || comment.Id == Guid.Empty || !PageKeepsComments)
            return draw();
        var key = CommentDrawKey(row, comment, look);
        var block = !drawing.ContainsKey(comment.Id) && keptComments.TryGetValue(comment.Id, out var kept) && kept.Keepable && kept.Key == key
            ? KeepComment(kept)
            : BuildComment(key, draw);
        drawing.TryAdd(comment.Id, block);
        var element = block.Elements[0];
        // Only the page's current stream takes it back in place: a stream the page let go of (StopTranscript, the manager's
        // page opened and closed) still holds it, and the new stream could not take a child of another element.
        if (!(inStream && ParentOf(element) is ChatStreamPanel holder && ReferenceEquals(holder, stream) && streamTask == row.Id)) Detach(element);
        return element;
    }

    LineBlock KeepComment(LineBlock kept)
    {
        CommentsKept++;
        kept.Writes.ToList().ForEach(write => write());
        return kept;
    }

    // Drawn and recorded as a List line is (Record), plus the answers' place keys it noted (AnswerButtons), which live in a
    // set and not in a registry by task id.
    LineBlock BuildComment(string key, Func<UIElement> draw)
    {
        CommentsBuilt++;
        var answersBefore = answersDrawn.ToHashSet();
        var block = Record(key, () => [draw()]);
        var answers = answersDrawn.Except(answersBefore).ToArray();
        return answers.Length == 0 ? block : block with { Writes = [.. block.Writes, () => answersDrawn.UnionWith(answers)] };
    }

    // Everything CommentOf draws a comment from, as text: the comment's own record (every member a scalar, so its printout
    // holds them all: its words, time, day, author, sign in a run, settled, marks, move offer), how it is drawn (bubble or
    // card, and the card's caption, which reads whether the task is Claude's), whether it is on its task's page (the Run
    // buttons' "Run here" and the settle hints read it), the window's folds and heights for it, the forty-line guard opened
    // or not, whether "Stop and send" goes under it, and, for the live question, the question, its answers and the refusal
    // note under them. Whether each of its recordings' files is there (VoicePlayChip dims a missing one, and reads it only
    // when drawn), the tasks a mention could name (pageTaskNames). And the day, as the List's lines key on it.
    string CommentDrawKey(TaskRowView row, TaskCommentView comment, CommentLook look) =>
        string.Join('\u0001',
            comment.ToString(),
            $"{row.Id}{look}{row.Claudes}{FullBubbles}{OnItsPage(row.Id)}",
            $"{longOpen.Contains(comment.Id)}{BodyHeight(CommentKey(comment.Id))}{streamState.OpenMessages.Contains("comment:" + comment.Id)}",
            comment.Mark is { Mark: CommentMark.Sent } ? $"{ChatThread.CarriesStopAndSend(comment, row.Comments)}" : "",
            comment.AsksNow ? AnswerKey(row) + "\u0002" + AnswerNoteFor(row) : "",
            string.Concat(TaskAudio.Split(comment.Markdown).Recordings.Select(recording =>
                TaskAudio.Resolve(recording.Path, StateDir) is { HasValue: true } path && System.IO.File.Exists(path.Value) ? "1" : "0")),
            pageTaskNames,
            $"{Now().ToLocalTime().Date:yyyy-MM-dd}");

    static DependencyObject? ParentOf(UIElement element) => LogicalTreeHelper.GetParent(element) ?? VisualTreeHelper.GetParent(element);

    // Takes an element out of whatever holds it, so it can be put somewhere else.
    static void Detach(UIElement element)
    {
        switch (ParentOf(element))
        {
            case Panel panel:
                panel.Children.Remove(element);
                break;
            case Decorator decorator when ReferenceEquals(decorator.Child, element):
                decorator.Child = null;
                break;
            case ContentControl control when ReferenceEquals(control.Content, element):
                control.Content = null;
                break;
        }
    }
}
