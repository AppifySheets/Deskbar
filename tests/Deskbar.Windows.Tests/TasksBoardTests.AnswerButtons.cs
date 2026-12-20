using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.App;

namespace Deskbar.Windows.Tests;

// The answer buttons under a task's question on its Inbox page. They post through the board's own AnswerWithOption.
public partial class TasksBoardTests
{
    static readonly string[] Answers = ["Yes, merge it", "No, wait for CI", "Rebase first, then merge it", "Close the pull request now"];

    // `asker`: the session that asks, so the question goes into the chat; none, and it shows in the amber-edged bubble.
    static (Board Board, Guid Task) AnswerPage(Maybe<string> asker, IReadOnlyList<string>? options = null, double width = Wide)
    {
        var t = Build(width: width);
        var id = t.Tasks.Create("Ship the fix", t.Gepha, Session("s1")).Value.Id;
        Assert.True(t.Tasks.Ask(id, "OK to merge?", asker, options ?? Answers).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        Click(LineOf(t.Window, id));
        return (t, id);
    }

    // The answers drawn on the page: under the question in its card at its own place in the chat (TasksWindow.QuestionCard.cs, whose
    // tests are TasksBoardTests.QuestionCard.cs), or in the bubble above the chat for a question the chat does not carry.
    static StackPanel AnswerRow(Board t) =>
        Inside(t.Window.InboxPageContent!).OfType<StackPanel>().Single(p => Equals(p.Tag, TasksWindow.AnswerButtonsTag));

    [Fact]
    public void The_answers_show_under_the_question_in_its_card_and_a_click_posts_one() => StaThread.Run(() =>
    {
        var (t, id) = AnswerPage("s1");
        using var _ = t;

        var row = AnswerRow(t);
        Assert.Equal(Answers, Inside(row).OfType<Button>().Select(b => AutomationProperties.GetName(b)));
        Assert.All(Inside(row).OfType<Button>(), b =>
        {
            Assert.True(b.Focusable);
            Assert.True(b.IsTabStop);
        });
        // Under the question's own text, in its comment, which is the card in the chat.
        var question = Inside(t.Window.InboxPageContent!).OfType<RichTextBox>()
            .First(b => new System.Windows.Documents.TextRange(b.Document.ContentStart, b.Document.ContentEnd).Text.Contains("OK to merge?"));
        Assert.Same(LogicalTreeHelper.GetParent(question), LogicalTreeHelper.GetParent(row));

        Click(ButtonNamed(row, Answers[1]));

        Assert.Contains(t.Tasks.Board.Tasks.Single(x => x.Id == id).Comments, c => c.Markdown == Answers[1] && c.SessionId.HasNoValue);
    });

    // A question the chat does not show (no question comment): the buttons go in its amber-edged bubble.
    [Fact]
    public void The_answers_show_in_the_question_bubble_when_the_chat_does_not_carry_it() => StaThread.Run(() =>
    {
        var (t, _) = AnswerPage(Maybe<string>.None);
        using var __ = t;

        var bubble = Inside(t.Window.InboxPageContent!).OfType<Border>().Single(b => Equals(b.Tag, TasksWindow.QuestionBubbleTag));
        Assert.Contains(AnswerRow(t), Inside(bubble));
    });

    // Buttons drawn for an older question are refused, and the page says so; nothing is posted.
    [Fact]
    public void A_click_on_the_answers_of_a_replaced_question_is_refused() => StaThread.Run(() =>
    {
        var (t, id) = AnswerPage("s1");
        using var _ = t;
        var stale = ButtonNamed(AnswerRow(t), Answers[0]);
        // A newer question with other answers replaces the one the button was drawn for.
        Assert.True(t.Tasks.Ask(id, "Which branch?", Maybe<string>.None, ["main", "release"]).IsSuccess);
        var comments = t.Tasks.Board.Tasks.Single(x => x.Id == id).Comments.Count;

        Click(stale);

        Assert.Equal(comments, t.Tasks.Board.Tasks.Single(x => x.Id == id).Comments.Count);
        Assert.Equal(["main", "release"], Inside(AnswerRow(t)).OfType<Button>().Select(b => AutomationProperties.GetName(b)));
        Assert.True(Inside(AnswerRow(t)).OfType<TextBlock>().Count() > 2);
    });

    // Four answers of forty characters on a narrow panel: all there, wrapped onto rows, none cut.
    [Fact]
    public void Long_answers_wrap_on_a_narrow_panel_and_are_never_cut() => StaThread.Run(() =>
    {
        string[] long40 = [new string('a', 40), new string('b', 40), new string('c', 40), new string('d', 40)];
        var (t, _) = AnswerPage("s1", long40, width: 380);
        using var __ = t;
        t.Window.UpdateLayout();

        var row = AnswerRow(t);
        Assert.Equal(long40, Inside(row).OfType<Button>().Select(b => AutomationProperties.GetName(b)));
        Assert.All(Inside(row).OfType<Button>().Select(b => Inside(b).OfType<TextBlock>().Single()), words =>
        {
            Assert.Equal(TextWrapping.Wrap, words.TextWrapping);
            Assert.Equal(TextTrimming.None, words.TextTrimming);
        });
        Assert.IsType<WrapPanel>(Inside(row).OfType<WrapPanel>().First());
    });
}

// Deskbar task 3593544c ("i had to click this pc only 3 times before it was recognized"): with a page open, the list's
// lines move behind it as other sessions work, and each move used to start the half second in which every button on the
// page ignores a click. The page's buttons now take only the page's own moves (TasksWindow.pageMovedAt).
public partial class TasksBoardTests
{
    // Right after another task's line changed in the list behind the page, an answer click still posts. Fails on the whole
    // list's guard (ClickIgnored reading linesChangedAt).
    [Fact]
    public void An_answer_click_posts_right_after_a_line_moved_behind_the_page() => StaThread.Run(() =>
    {
        var clock = ClickStart;
        using var t = Build(clickClock: () => clock);
        var id = t.Tasks.Create("Ship the fix", t.Gepha, Session("s1")).Value.Id;
        Assert.True(t.Tasks.Ask(id, "OK to merge?", "s1", Answers).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        clock = clock.AddSeconds(2);
        Click(LineOf(t.Window, id));
        Assert.Equal(id, t.Window.InboxPageShown);
        clock = clock.AddSeconds(2);

        // Another task starts asking: a new line in the list under the page, drawn at this very moment.
        var other = t.Tasks.Create("Another task", t.Gepha, Session("s2")).Value.Id;
        Assert.True(t.Tasks.Ask(other, "Which branch?", "s2", ["main", "release"]).IsSuccess);
        Assert.Equal(id, t.Window.InboxPageShown);

        Click(ButtonNamed(AnswerRow(t), Answers[0]));

        Assert.Contains(t.Tasks.Board.Tasks.Single(x => x.Id == id).Comments, c => c.Markdown == Answers[0] && c.SessionId.HasNoValue);
    });

    // The page's own guard still holds: right after the page itself opened, a click on an answer is not trusted, and the
    // same click half a second later is.
    [Fact]
    public void An_answer_click_right_after_the_page_opened_waits_out_the_half_second() => StaThread.Run(() =>
    {
        var clock = ClickStart;
        using var t = Build(clickClock: () => clock);
        var id = t.Tasks.Create("Ship the fix", t.Gepha, Session("s1")).Value.Id;
        Assert.True(t.Tasks.Ask(id, "OK to merge?", "s1", Answers).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        clock = clock.AddSeconds(2);
        Click(LineOf(t.Window, id));
        Assert.Equal(id, t.Window.InboxPageShown);
        var comments = t.Tasks.Board.Tasks.Single(x => x.Id == id).Comments.Count;

        Click(ButtonNamed(AnswerRow(t), Answers[0]));
        Assert.Equal(comments, t.Tasks.Board.Tasks.Single(x => x.Id == id).Comments.Count);

        clock = clock.AddSeconds(1);
        Click(ButtonNamed(AnswerRow(t), Answers[0]));
        Assert.Contains(t.Tasks.Board.Tasks.Single(x => x.Id == id).Comments, c => c.Markdown == Answers[0] && c.SessionId.HasNoValue);
    });
}

// Deskbar task fa180527 ("had to click 3 times before that answer landed, it kept blinking under me"): right after an ask
// the page redraws again and again (the turn ending, the status, the checks of a pull request), and each redraw restarted
// the page's half second, so the clicks on answers that never moved were dropped. An answer's click now waits only for
// that answer's own place to settle (TasksWindow.AnswerMovedLately).
public partial class TasksBoardTests
{
    // Lets the answers' Loaded run, which records where each one sits.
    static void PumpLoaded(Board t) => t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

    // A redraw of the page that leaves the answers where they were does not start their half second. Fails on the page's
    // half second (the guard reading pageMovedAt).
    [Fact]
    public void An_answer_click_posts_right_after_a_redraw_that_left_it_in_place() => StaThread.Run(() =>
    {
        var clock = ClickStart;
        using var t = Build(clickClock: () => clock);
        var id = t.Tasks.Create("Ship the fix", t.Gepha, Session("s1")).Value.Id;
        Assert.True(t.Tasks.Ask(id, "OK to merge?", "s1", Answers).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        clock = clock.AddSeconds(2);
        Click(LineOf(t.Window, id));
        Assert.Equal(id, t.Window.InboxPageShown);
        PumpLoaded(t);
        var before = ButtonNamed(AnswerRow(t), Answers[0]);
        var placeBefore = before.TranslatePoint(new Point(0, 0), t.Window);
        clock = clock.AddSeconds(2);

        // The page's own task changes in a way that redraws the page (its key changes) at this very moment.
        Assert.True(t.Tasks.SetPriority(id, true).IsSuccess);
        PumpLoaded(t);
        var after = ButtonNamed(AnswerRow(t), Answers[0]);
        // The page keeps the card that did not change (Deskbar task dba70eed, TasksWindow.PageReuse.cs): the same button.
        Assert.Same(before, after);
        Assert.Equal(placeBefore, after.TranslatePoint(new Point(0, 0), t.Window));

        Click(after);

        Assert.Contains(t.Tasks.Board.Tasks.Single(x => x.Id == id).Comments, c => c.Markdown == Answers[0] && c.SessionId.HasNoValue);
    });

    // An answer that has just appeared is still guarded once laid out: its own place is new, so its half second runs.
    [Fact]
    public void A_new_answer_laid_out_still_waits_out_its_half_second() => StaThread.Run(() =>
    {
        var clock = ClickStart;
        using var t = Build(clickClock: () => clock);
        var id = t.Tasks.Create("Ship the fix", t.Gepha, Session("s1")).Value.Id;
        Assert.True(t.Tasks.Ask(id, "OK to merge?", "s1", Answers).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        clock = clock.AddSeconds(2);
        Click(LineOf(t.Window, id));
        PumpLoaded(t);
        var comments = t.Tasks.Board.Tasks.Single(x => x.Id == id).Comments.Count;

        Click(ButtonNamed(AnswerRow(t), Answers[0]));
        Assert.Equal(comments, t.Tasks.Board.Tasks.Single(x => x.Id == id).Comments.Count);

        clock = clock.AddSeconds(1);
        Click(ButtonNamed(AnswerRow(t), Answers[0]));
        Assert.Contains(t.Tasks.Board.Tasks.Single(x => x.Id == id).Comments, c => c.Markdown == Answers[0] && c.SessionId.HasNoValue);
    });
}
