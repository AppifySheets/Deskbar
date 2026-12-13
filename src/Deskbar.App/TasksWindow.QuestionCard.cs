using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE QUESTION A TASK WAITS ON IS A CARD IN ITS CHAT, AT ITS OWN PLACE IN TIME (task 8da39041, replacing what task 0ff2091c did).
//
// Task 0ff2091c (2026-12-09, the owner: "when there's a question and if convo moves, those questions may hide and they
// shouldn't"). Since task 968c2216 the question lives in the chat, as the bubble `task ask` wrote, and a chat keeps moving
// after the ask: Claude's reply that ends the asking turn, keep-warm rounds through a night's wait, Deskbar's own lines,
// another session's comment. The page opens at the chat's end (SettlePageScroll), so every one of those pushed the question's
// bubble further up, out of view, and the page read as if nothing waited on the user. So the page docked a COPY of the question,
// in the amber "Claude asks" card, above the comment box, whenever the chat's own bubble was less than half in view.
//
// Task 8da39041, round 1 (2026-12-10, a user: "if I scroll up it means I want to read what's up there, so no need for this
// 'Claude asks' window to hide everything"). The docked copy sat over the chat exactly when a reader scrolled up to read it, and
// covered up to a third of the page. And a question told only by orange text is weak for a reader who cannot tell colours apart.
// The design picked: the question is drawn ONCE, as that card, scrolling with the chat, nothing docked. Round 1 PINNED the
// card as the last thing of the chat, after every comment and message, so that it was in view when the page opened.
//
// Round 3 (the same user, after trying it: "when I write a response, my response ended up on top of 'Claude asks' even though I
// wrote it after it. Just make it like a normal chat response, but with a different style."). A reply written after the question
// was drawn ABOVE it, which reads wrong in a chat. So the card is no longer pinned: it is an ordinary element of the chat, at its
// own place in time order like any bubble, and is told apart only by its look. Whatever is written after the question (the user's
// reply, Claude's later messages, Deskbar's lines) is drawn below it. KNOWN CONSEQUENCE: messages written after the question
// push it up, so on a long page the question can be above the fold. The page's state mark and the List line still say that the
// task waits on the user, and the chat is a chat: scroll up to the question as to any earlier message.
//
// WHAT THE CARD IS. The frame, the edge and the caption of the amber bubble the page draws for a question the chat does not
// carry (AskBubble, the caption AskCaption), around the comment's body drawn as every comment on the page draws it (CommentOf:
// full markdown, the page's reading size and ink, links, pictures, the forty-line guard), then the answer buttons, then under
// the card the comment's own line (author, time, Settle on hover: Ruling 62, any comment can be settled), which
// ChatThread.Message draws. The text is the page's normal reading ink at normal weight, never orange and never semibold: the
// question is told by its frame, its icon and its caption, never by the colour of its text. The card fills a bubble's share of
// the chat, on the left (task e4379ee9: across the whole chat it "seems too wide", past the edge every bubble stops at). It
// carries LiveQuestionTag.
//
// WHERE IT GOES. Nowhere special: Thread hands every shown comment to ChatStreamFor, and its DrawnInTime draws the live
// question (LiveQuestionCard) as the card, at the place its time gives it, in the plain thread and among a session's messages
// in the stream alike. It has no margin of its own, its time is its plain time ("14:05"), and it stands under its own day's line
// as every bubble does. The run that signs the other comments (GroupedInStream, ChatThread.Grouped) counts it as it counts any
// comment. The comment stays among the thread's SHOWN comments (ThreadComments), and DetailShown reads that to keep the question
// out of the page's detail: the question is drawn once, in the chat, never also above it.
//
// WHEN IT STOPS BEING THE QUESTION (answered, settled, another question asked) the comment is no longer AsksNow, and it does
// not leave the chat: it is drawn at its own place in time order as a PAST QUESTION'S CARD, the same frame and body as the live
// card, with its caption in the past tense ("CLAUDE ASKED", "WAITED ON YOU", AskCaption with `past`), no answer buttons (they
// follow AsksNow), and the dim every settled comment has. It carries PastQuestionTag, never LiveQuestionTag: a page
// has exactly one live card. Why (task 8da39041, a user, 2026-12-10, after trying the card): "it's not really a chat element,
// it disappears: I answered and that card is completely gone. I want it to be part of the chat, like other history." Drawn as an
// ordinary bubble the answered question read as gone, because the thing the user had been looking at, a framed card, was not there
// any more. LiveQuestionCard and PastQuestionCard decide, and ChatStreamFor draws them at both of its places (the plain thread and
// the stream).
//
// WHAT IS NOT A CARD. A question the chat does not carry (folded away, or asked before questions went into the thread) keeps
// PageBody's bubble above the chat. A DEPLOY HAND-OVER IS NOT A QUESTION (task 1565789d, DeployWait), so while the task waits
// on it it gets no "Claude asks" card: its comment stays where it was and as it was, the orange bubble at its own place in the
// chat. KNOWN LIMIT: a comment does not record whether its ask was a deploy hand-over, so once it is no longer the live one a
// past deploy hand-over is drawn as a past question's card. The List's thread and the List look's task window keep the orange
// bubble for the live question and the plain bubble for a past one: only a task's own page draws cards.
public partial class TasksWindow
{
    /// <summary>The Tag of the card that is the question the task waits on, at its own place in a page's chat (TaskCommentView.AsksNow).</summary>
    internal const string LiveQuestionTag = "chat-live-question";

    /// <summary>The Tag of a past question's card: a question an ask wrote that is no longer the live one, at its own place in the chat.</summary>
    internal const string PastQuestionTag = "chat-past-question";

    // The InboxMark of the page whose thread is being built (PageBody sets it beside threadOnPage), so a deploy hand-over
    // can be told from a question while the chat is built.
    InboxMark? pageMark;

    // Whether a comment drawn at its place in time order is the live question's card: on a task's own page (the rule that docks
    // the box, BoxDocks), the question the task waits on now, when what it waits on is not a deploy hand-over (which stays the
    // orange bubble at its own place). A task being closed keeps its card through the seconds of Undo: a card that turned into
    // a bubble for those seconds would only make the page move.
    bool LiveQuestionCard(TaskRowView row, TaskCommentView comment) =>
        threadOnPage && BoxDocks(row.Id) && pageMark != InboxMark.WaitsForDeploy && comment.AsksNow;

    // Whether a comment drawn at its place in time order is a past question's card: on a task's own page (the rule that docks
    // the box, BoxDocks, as for the live card), a question an ask wrote that the task no longer waits on.
    bool PastQuestionCard(TaskRowView row, TaskCommentView comment) =>
        threadOnPage && BoxDocks(row.Id) && comment.Asks && !comment.AsksNow;

    /// <summary>
    /// Whether a bubble whose top is <paramref name="top"/> DIP below the top of a view <paramref name="viewport"/> DIP tall
    /// is on show: at least half of it is in the view, or, for a bubble taller than the view, half the view is bubble. The List
    /// look's task window decides by it when its header box carries the question again (TaskDetailWindow.QuestionOnShow).
    /// </summary>
    internal static bool BubbleOnShow(double top, double height, double viewport) =>
        height > 0 && viewport > 0 && Math.Min(top + height, viewport) - Math.Max(top, 0) >= Math.Min(height, viewport) / 2;
}
