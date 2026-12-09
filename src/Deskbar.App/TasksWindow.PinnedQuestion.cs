using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE QUESTION STAYS IN SIGHT WHILE THE CHAT MOVES ON (task 0ff2091c, the owner: "when there's a question and if convo
// moves, those questions may hide and they shouldn't").
//
// Since task 968c2216 the question a task waits on lives in its chat, as the bubble `task ask` wrote, and the page draws it
// nowhere else, so it is never shown twice. But a chat keeps moving after the ask: Claude's reply that ends the asking turn,
// keep-warm rounds through a night's wait, Deskbar's own lines, another session's comment. The page opens at the chat's end
// (SettlePageScroll), so every one of those pushes the question's bubble further up, out of view, and the page then reads as
// if nothing waited on him.
//
// So a task's page (in the panel, and in a task window, which draws the same page) docks a copy of the question above the
// comment box, in the docked area the permission card and the working line already share (TasksWindow.DockedBox.cs), whenever
// the chat's own bubble of it is not on screen. Same look as the "Claude asks" bubble drawn for a question the chat does not
// carry (AskBubble), answer buttons included, so the question can be answered from where he types. Once the bubble is back
// in view (he scrolled up to it), the copy goes, and the question is again drawn once.
//
// ON SCREEN means at least half of the bubble is inside the chat's view, or, for a bubble taller than the view, half the
// view is bubble (BubbleOnShow). The view it is measured against is the chat's view WITH the copy's room added back, the
// view the chat would have without the copy. Against the bare view the rule looped (review finding): showing the copy
// shrinks the view, and the "half the view" bar for a tall question shrinks with it, so the bubble counted as on show
// again, the copy went, and so on at every layout. Against the steady view, showing the copy can only move the bubble
// further out (the chat keeps its end in view, KeepEndInView) and taking it away only further in, so it settles.
//
// The copy is checked on every change of the chat's scroller (its offset, its content, its view): a new message arriving,
// a scroll, the box growing. The chat's bubble is found by its Tag (LiveQuestionTag, set in CommentOf), once per page
// and again only if the one found has left the chat; a search that found none is not repeated until the chat's content
// changes, so a question folded behind "N earlier" does not cost a walk of the page per wheel notch.
//
// A DEPLOY HAND-OVER IS NOT A QUESTION (task 1565789d, DeployWait): its page draws it as an instruction, never in the
// amber bubble, so it gets no copy either.
//
// THE COPY APPEARING MOVES WHAT WAS ABOVE THE BOX, so the page's click guard starts as a redraw starts it (ClickIgnored):
// a click aimed at the newest chat line in that moment does not land on an answer.
public partial class TasksWindow
{
    /// <summary>The Tag of the chat bubble of the question the task waits on now (TaskCommentView.AsksNow).</summary>
    internal const string LiveQuestionTag = "chat-live-question";

    /// <summary>The Tag of the question's copy docked above a page's comment box, for the tests.</summary>
    internal const string PinnedQuestionTag = "page-pinned-question";

    // The chat bubble the docked copy last measured, so a scroll does not walk the page for it each time, and whether a
    // search found none since the chat's content last changed.
    FrameworkElement? liveQuestionBubble;
    bool liveQuestionMissing;

    // The docked copy of the question for a page whose chat carries it, collapsed until the chat's bubble leaves the view;
    // null when the task waits on no question, the chat does not carry it (PageBody then draws the question above the
    // chat), or what it waits on is a deploy.
    UIElement? PinnedQuestion(TaskRowView row, InboxMark mark, ScrollViewer scroller, DockPanel dock)
    {
        liveQuestionBubble = null;
        liveQuestionMissing = false;
        if (row.Closing || mark == InboxMark.WaitsForDeploy || row.Comments.FirstOrDefault(c => c.AsksNow) is not { } asked) return null;
        var detail = DetailText(row, asked.Markdown);
        // As PageBody draws the question's text in its bubble: full, wrapped, at the page's reading size.
        detail.FontSize = 13;
        detail.FontWeight = FontWeights.Normal;
        detail.Foreground = InboxLook.Ink;
        detail.TextWrapping = TextWrapping.Wrap;
        detail.TextTrimming = TextTrimming.None;
        var card = AskBubble(row, detail, PinnedQuestionTag, new Thickness(10, 6, 10, 4));
        // A long question scrolls inside itself past a third of the page, as the comment box does, so the chat keeps its room.
        var holder = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Content = card,
            Visibility = Visibility.Collapsed,
        };
        void Limit() => holder.MaxHeight = Math.Max(96, (dock.ActualHeight > 0 ? dock.ActualHeight : InboxPage.ActualHeight) / 3);
        Limit();
        dock.SizeChanged += (_, _) => Limit();
        scroller.ScrollChanged += (_, e) =>
        {
            // Only the chat's own scroller: every bubble's text box has one too, and their changes bubble up through it.
            if (!ReferenceEquals(e.OriginalSource, scroller)) return;
            if (e.ExtentHeightChange != 0) liveQuestionMissing = false;
            // The steady view: the chat's own, plus the copy's room while it shows (see the header).
            var steady = scroller.ViewportHeight + (holder.Visibility == Visibility.Visible ? holder.ActualHeight : 0);
            var wanted = QuestionInView(scroller, steady) ? Visibility.Collapsed : Visibility.Visible;
            if (holder.Visibility == wanted) return;
            holder.Visibility = wanted;
            if (wanted == Visibility.Visible) linesChangedAt = ClickClock();
        };
        return holder;
    }

    // Whether the chat's bubble of the question is on screen in `scroller`, measured against a view `viewport` tall
    // (BubbleOnShow). A bubble not drawn at all is not.
    bool QuestionInView(ScrollViewer scroller, double viewport)
    {
        if (liveQuestionBubble is not { } bubble || !Equals(bubble.Tag, LiveQuestionTag) || !bubble.IsDescendantOf(scroller))
        {
            bubble = liveQuestionMissing ? null : Find(scroller, LiveQuestionTag);
            liveQuestionBubble = bubble;
            liveQuestionMissing = bubble is null;
        }
        if (bubble is null || !bubble.IsVisible) return false;
        var top = bubble.TransformToAncestor(scroller).Transform(new Point(0, 0)).Y;
        return BubbleOnShow(top, bubble.ActualHeight, viewport);
    }

    /// <summary>
    /// Whether a bubble whose top is <paramref name="top"/> DIP below the top of a view <paramref name="viewport"/> DIP tall
    /// is on show: at least half of it is in the view, or, for a bubble taller than the view, half the view is bubble.
    /// </summary>
    internal static bool BubbleOnShow(double top, double height, double viewport) =>
        height > 0 && viewport > 0 && Math.Min(top + height, viewport) - Math.Max(top, 0) >= Math.Min(height, viewport) / 2;

    // The first element under `root` with the given Tag, depth first, or null.
    static FrameworkElement? Find(DependencyObject root, string tag) =>
        Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(root))
            .Select(i => VisualTreeHelper.GetChild(root, i))
            .Select(child => child is FrameworkElement { Tag: string t } found && t == tag ? found : Find(child, tag))
            .FirstOrDefault(found => found is not null);
}
