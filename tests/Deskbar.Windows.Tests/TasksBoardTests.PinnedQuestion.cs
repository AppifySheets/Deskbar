using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// The question stays in sight while the chat moves on (task 0ff2091c, TasksWindow.PinnedQuestion.cs): a copy of it docks
// above the page's comment box while the chat's bubble of it is out of view, and goes once the bubble is back.
public partial class TasksBoardTests
{
    // The docked copy's bubble, or an empty scope when the page has none.
    static object PinnedCard(Board t) =>
        (object?)Inside(t.Window.InboxPageContent!).OfType<Border>().SingleOrDefault(b => Equals(b.Tag, TasksWindow.PinnedQuestionTag))
        ?? new StackPanel();

    // The ScrollViewer the copy sits in: what is collapsed while the chat shows the question.
    static ScrollViewer PinnedHolder(Board t) =>
        Inside(t.Window.InboxPageContent!).OfType<ScrollViewer>().Single(s => s.Content is Border { Tag: TasksWindow.PinnedQuestionTag });

    // A page whose question is followed by `after` comments of the asking session, each tall enough to push it up.
    static (Board Board, Guid Task) QuestionThenChat(int after)
    {
        var t = Build(width: Wide);
        var id = t.Tasks.Create("Ship the fix", t.Gepha, Session("s1")).Value.Id;
        Assert.True(t.Tasks.Ask(id, "OK to merge?", "s1", Answers).IsSuccess);
        var tall = string.Join("\n\n", Enumerable.Range(1, 8).Select(i => $"Line {i} of a long note the session wrote after asking."));
        Enumerable.Range(1, after).ToList().ForEach(i => Assert.True(t.Tasks.Comment(id, "s1", $"Note {i}\n\n{tall}").IsSuccess));
        t.Controller.Show();
        ChooseInbox(t);
        Click(LineOf(t.Window, id));
        t.Window.UpdateLayout();
        return (t, id);
    }

    [Theory]
    [InlineData(0, 100, 600, true)]     // wholly in view
    [InlineData(-40, 100, 600, true)]   // 60 of 100 in view
    [InlineData(-60, 100, 600, false)]  // 40 of 100 in view
    [InlineData(560, 100, 600, false)]  // 40 of 100 in view at the bottom
    [InlineData(-900, 100, 600, false)] // far above
    [InlineData(-100, 1000, 600, true)] // taller than the view, filling it
    [InlineData(400, 1000, 600, false)] // taller than the view, a third of it
    [InlineData(0, 0, 600, false)]      // not laid out
    public void A_bubble_is_on_show_when_half_of_it_or_half_the_view_is_in_view(double top, double height, double viewport, bool shown) =>
        Assert.Equal(shown, TasksWindow.BubbleOnShow(top, height, viewport));

    [Fact]
    public void A_question_the_chat_scrolled_away_docks_above_the_box_with_its_answers() => StaThread.Run(() =>
    {
        var (t, id) = QuestionThenChat(after: 6);
        using var _ = t;
        Assert.Equal(TaskStatus.WaitingOnYou, t.Tasks.Board.Tasks.Single(x => x.Id == id).Status);

        // Opened at its end, the chat's bubble of the question is far above the view: the copy shows.
        Assert.Equal(Visibility.Visible, PinnedHolder(t).Visibility);
        Assert.Contains(Inside(PinnedCard(t)).OfType<TextBlock>(), b => b.Text.Contains("OK to merge?")
            || b.Inlines.OfType<System.Windows.Documents.Run>().Any(r => r.Text.Contains("OK to merge?")));
        var row = Inside(PinnedCard(t)).OfType<StackPanel>().Single(p => Equals(p.Tag, TasksWindow.AnswerButtonsTag));
        Assert.Equal(Answers, Inside(row).OfType<Button>().Select(b => AutomationProperties.GetName(b)));

        // An answer from the copy posts like one from the chat.
        Click(ButtonNamed(row, Answers[1]));
        Assert.Contains(t.Tasks.Board.Tasks.Single(x => x.Id == id).Comments, c => c.Markdown == Answers[1] && c.SessionId.HasNoValue);
    });

    [Fact]
    public void The_copy_goes_when_the_chat_is_scrolled_back_to_the_question() => StaThread.Run(() =>
    {
        var (t, _) = QuestionThenChat(after: 6);
        using var __ = t;
        Assert.Equal(Visibility.Visible, PinnedHolder(t).Visibility);

        t.Window.InboxPageScroller!.ScrollToHome();
        t.Window.UpdateLayout();

        Assert.Equal(Visibility.Collapsed, PinnedHolder(t).Visibility);
    });

    [Fact]
    public void A_question_still_in_view_is_drawn_once() => StaThread.Run(() =>
    {
        var (t, _) = QuestionThenChat(after: 0);
        using var __ = t;

        Assert.Equal(Visibility.Collapsed, PinnedHolder(t).Visibility);
    });

    // A question the chat does not carry is drawn above the chat in its own bubble (PageBody), never docked as well.
    [Fact]
    public void A_question_the_chat_does_not_carry_docks_no_copy() => StaThread.Run(() =>
    {
        var (t, _) = AnswerPage(Maybe<string>.None);
        using var __ = t;

        Assert.Contains(Inside(t.Window.InboxPageContent!).OfType<Border>(), b => Equals(b.Tag, TasksWindow.QuestionBubbleTag));
        Assert.DoesNotContain(Inside(t.Window.InboxPageContent!).OfType<Border>(), b => Equals(b.Tag, TasksWindow.PinnedQuestionTag));
    });
}
