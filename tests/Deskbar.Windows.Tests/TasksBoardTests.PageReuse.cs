using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.App;

namespace Deskbar.Windows.Tests;

// A task's page keeps the comments that did not change (Deskbar task dba70eed, TasksWindow.PageReuse.cs): a redraw for
// something the question's card does not show (the header's brief, another comment) hands back the same card and the same
// answer buttons, so nothing under the pointer is rebuilt; a change the card does show (the question) builds it again.
public partial class TasksBoardTests
{
    [Fact]
    public void A_redraw_for_the_header_keeps_the_question_card_and_its_answers() => StaThread.Run(() =>
    {
        var (t, id) = AskedAmongSessionItems(after: 1);
        using var _ = t;
        var card = Card(t);
        var answers = AnswerButtonsIn(card);

        // The brief is drawn in the page's header (PageBrief) and its time is in the page's redraw signature: a sure redraw.
        Assert.True(t.Tasks.SetBrief(id, "We chose SQLite.").IsSuccess);
        t.Window.UpdateLayout();

        Assert.Same(card, Card(t));
        Assert.Equal(answers, AnswerButtonsIn(Card(t)));
        Assert.True(t.Window.CommentsKept > 0, $"kept {t.Window.CommentsKept}, built {t.Window.CommentsBuilt}");
        Assert.Contains(card, Inside(t.Window.InboxPageScroller!));
    });

    [Fact]
    public void A_new_comment_builds_only_itself_and_keeps_the_card() => StaThread.Run(() =>
    {
        var (t, id) = AskedAmongSessionItems(after: 1);
        using var _ = t;
        var card = Card(t);

        Assert.True(t.Tasks.Comment(id, "s1", "One more note from the session.").IsSuccess);
        t.Window.UpdateLayout();

        Assert.Same(card, Card(t));
        // The new note, and at most the note above it, whose sign in the session's run of bubbles changes (ChatThread.Grouped).
        Assert.InRange(t.Window.CommentsBuilt, 1, 2);
    });

    [Fact]
    public void A_new_question_builds_a_new_card() => StaThread.Run(() =>
    {
        var (t, id) = AskedAmongSessionItems(after: 1);
        using var _ = t;
        var card = Card(t);

        Assert.True(t.Tasks.Ask(id, "And now, OK to deploy?", "s1", Answers).IsSuccess);
        t.Window.UpdateLayout();

        Assert.NotSame(card, Card(t));
        Assert.Contains(TextsIn(Card(t)), text => text.Contains("OK to deploy"));
    });

    [Fact]
    public void A_plain_thread_page_keeps_its_card_across_a_redraw() => StaThread.Run(() =>
    {
        var t = Build(width: Wide);
        using var _ = t;
        var id = t.Tasks.Create("Ship the fix", t.Gepha, Session("s1")).Value.Id;
        Assert.True(t.Tasks.Ask(id, AskedText, "s1", Answers).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        Click(LineOf(t.Window, id));
        t.Window.UpdateLayout();
        var card = Card(t);

        Assert.True(t.Tasks.Comment(id, Maybe<string>.None, "A word of mine.").IsSuccess);
        t.Window.UpdateLayout();

        Assert.Same(card, Card(t));
        Assert.Contains(card, Inside(t.Window.InboxPageScroller!));
    });

    static List<Button> AnswerButtonsIn(FrameworkElement card) =>
        Inside(Inside(card).OfType<StackPanel>().Single(p => Equals(p.Tag, TasksWindow.AnswerButtonsTag))).OfType<Button>()
            .Where(b => Answers.Contains(AutomationProperties.GetName(b))).ToList();
}
