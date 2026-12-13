using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// The question a task waits on is a card in its page's chat, at its own place in time order, like any message (task 8da39041,
// TasksWindow.QuestionCard.cs): drawn once, never docked above the comment box and never in orange text. Task 0ff2091c had
// docked a copy of the question above the box while the chat's bubble of it was out of view; a user (2026-12-10) found that
// it covered the chat exactly when a reader scrolled up to read it. Round 1 pinned the card as the last thing of the chat; the same
// user then found that the reply written after the question, was drawn ABOVE it, so the card is an ordinary element of the
// chat now, and what is written after it is below it. Once it is no longer the question the task waits on, it stays in the chat
// as a past question's card at its own place (PastQuestionTag), because the same user found an answered question that turned
// into an ordinary bubble "completely gone".
public partial class TasksBoardTests
{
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

    const string AskedText = "OK to merge?";

    // Paragraphs tall enough to push what is above them out of the view.
    static string TallNote(string name) =>
        string.Join("\n\n", Enumerable.Range(1, 8).Select(i => $"Line {i} of {name}, a long note written after asking."));

    // A page whose question is followed by `after` comments of the asking session and by the session's own messages and
    // steps (the stream), the last of which is later than the question. `ended`: a session with no process, so the stream
    // ends in its dim foot note.
    static (Board Board, Guid Task) AskedAmongSessionItems(int after = 2, bool ended = false)
    {
        var fake = new FakeTranscript();
        fake.Add(ClaudeSaid("A message from before the ask.", 0, "before"));
        fake.Add(ClaudeSaid(TallNote("a message"), 200, "after-1"));
        fake.Add(StepsRun("r1", 201, ReadStep("a", "Dock.cs"), ReadStep("b", "Bar.cs")));
        fake.Add(ClaudeSaid(TallNote("a second message"), 202, "after-2"));
        var t = ended
            ? BuildWithTranscript(fake, workingOf: _ => 0,
                sessionsOf: task => task.Sessions.Select(s => new SessionView(s.Id, s.Joined, SessionState.Ended)).ToArray())
            : BuildWithTranscript(fake);
        var id = SessionTask(t, session: Session("s1", live: !ended));
        Assert.True(t.Tasks.Ask(id, AskedText, "s1", Answers).IsSuccess);
        Enumerable.Range(1, after).ToList().ForEach(i => Assert.True(t.Tasks.Comment(id, "s1", $"Note {i}\n\n{TallNote("note " + i)}").IsSuccess));
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(id);
        t.Window.UpdateLayout();
        return (t, id);
    }

    // The elements tagged as the question's card on the page: none, or the one card.
    static List<FrameworkElement> Cards(Board t) =>
        Inside(t.Window.InboxPageContent!).OfType<FrameworkElement>().Where(e => Equals(e.Tag, TasksWindow.LiveQuestionTag)).ToList();

    static FrameworkElement Card(Board t) => Assert.Single(Cards(t));

    // The elements tagged as a past question's card: one for each question that is no longer the live one.
    static List<FrameworkElement> PastCards(Board t) =>
        Inside(t.Window.InboxPageContent!).OfType<FrameworkElement>().Where(e => Equals(e.Tag, TasksWindow.PastQuestionTag)).ToList();

    // The element that dims a settled comment (its bubble's outer element, above the tagged card), or null: the card's nearest
    // ancestor below the scroller whose opacity is not 1.
    static double OpacityAround(FrameworkElement card, ScrollViewer scroller)
    {
        for (DependencyObject node = card; node is not null && node != scroller; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement { Opacity: < 1 } dim) return dim.Opacity;
        return 1;
    }

    // Every text the scope draws, from its text boxes and its text blocks.
    static List<string> TextsIn(object scope) =>
        Inside(scope).SelectMany(e => e switch
        {
            RichTextBox box => [TextOf(box)],
            TextBlock block => [block.Text.Length > 0 ? block.Text : string.Concat(block.Inlines.OfType<Run>().Select(r => r.Text))],
            _ => (string[])[],
        }).ToList();

    // Where an element's top and bottom are in the scroller's view.
    static double TopIn(FrameworkElement element, ScrollViewer scroller) => element.TransformToAncestor(scroller).Transform(new Point(0, 0)).Y;

    static double BottomIn(FrameworkElement element, ScrollViewer scroller) => TopIn(element, scroller) + element.ActualHeight;

    // The text boxes of the chat, the comments and the session's messages, outside the card.
    static List<RichTextBox> ChatBodies(Board t, FrameworkElement card)
    {
        var inCard = Inside(card).ToHashSet();
        return Inside(t.Window.InboxPageScroller!).OfType<RichTextBox>().Where(b => b.IsReadOnly && !inCard.Contains(b)).ToList();
    }

    [Fact]
    public void The_question_is_one_card_at_its_place_in_time_with_what_came_after_it_below_and_before_it_above() => StaThread.Run(() =>
    {
        var (t, id) = AskedAmongSessionItems(after: 2, ended: true);
        using var _ = t;
        // The user's own reply, written after the question (the report: "my response ended up on top of 'Claude asks'").
        Assert.True(t.Tasks.Comment(id, Maybe<string>.None, "My reply, written after the question.").IsSuccess);
        t.Window.UpdateLayout();
        var scroller = t.Window.InboxPageScroller!;

        // Exactly one card, inside the chat's own scroller, holding the caption, the question and its answer buttons.
        var card = Card(t);
        Assert.Contains(card, Inside(scroller));
        Assert.Contains("CLAUDE ASKS", TextsIn(card));
        Assert.Contains(TextsIn(card), text => text.Contains(AskedText));
        var row = Inside(card).OfType<StackPanel>().Single(p => Equals(p.Tag, TasksWindow.AnswerButtonsTag));
        Assert.Equal(Answers, Inside(row).OfType<Button>().Select(b => AutomationProperties.GetName(b)));

        // Before it in time, above it: the session's message from before the ask.
        var bodies = ChatBodies(t, card);
        var before = Assert.Single(bodies, b => TextOf(b).Contains("A message from before the ask"));
        Assert.True(BottomIn(before, scroller) <= TopIn(card, scroller) + 0.5);
        // After it in time, below it: the reply, the two comments after the ask, the session's later messages and steps, and
        // the stream's foot note.
        var after = bodies.Where(b => b != before).ToList();
        var steps = Inside(scroller).OfType<FrameworkElement>().Where(e => Equals(e.Tag, ChatStepsView.RowTag)).ToList();
        var note = Assert.Single(Inside(scroller).OfType<TextBlock>(), b => Equals(b.Tag, ChatStreamPanel.NoteTag));
        // His reply, the two notes and the session's two later messages, at least.
        Assert.True(after.Count >= 5, $"only {after.Count} text boxes after the card");
        Assert.Contains(after, b => TextOf(b).Contains("My reply, written after the question"));
        Assert.NotEmpty(steps);
        Assert.All(after.Cast<FrameworkElement>().Concat(steps).Append(note), other => Assert.True(TopIn(other, scroller) >= BottomIn(card, scroller) - 0.5));
    });

    [Fact]
    public void In_a_chat_with_no_session_to_read_a_comment_before_the_question_is_above_it_and_one_after_it_below() => StaThread.Run(() =>
    {
        var t = Build(width: Wide);
        using var _ = t;
        var id = t.Tasks.Create("Ship the fix", t.Gepha, Session("s1")).Value.Id;
        Assert.True(t.Tasks.Comment(id, "s1", "Note 0\n\nA note written before the question.").IsSuccess);
        Assert.True(t.Tasks.Ask(id, AskedText, "s1", Answers).IsSuccess);
        Enumerable.Range(1, 3).ToList().ForEach(i => Assert.True(t.Tasks.Comment(id, "s1", $"Note {i}\n\n{TallNote("note " + i)}").IsSuccess));
        t.Controller.Show();
        ChooseInbox(t);
        Click(LineOf(t.Window, id));
        Assert.True(t.Tasks.Comment(id, Maybe<string>.None, "My reply, written after the question.").IsSuccess);
        t.Window.UpdateLayout();
        var scroller = t.Window.InboxPageScroller!;

        var card = Card(t);
        var bodies = ChatBodies(t, card);
        Assert.Equal(5, bodies.Count);
        var above = Assert.Single(bodies, b => TextOf(b).Contains("A note written before the question"));
        Assert.True(BottomIn(above, scroller) <= TopIn(card, scroller) + 0.5);
        var below = bodies.Where(b => b != above).ToList();
        Assert.Equal(4, below.Count);
        Assert.All(below, body => Assert.True(TopIn(body, scroller) >= BottomIn(card, scroller) - 0.5));
        // The reply is the last thing in the chat, under the card, as in any chat.
        Assert.Contains("My reply, written after the question", TextOf(below.MaxBy(b => TopIn(b, scroller))!));
    });

    [Fact]
    public void The_question_text_is_on_the_page_once() => StaThread.Run(() =>
    {
        var (t, _) = AskedAmongSessionItems();
        using var _ = t;

        // Not also at its place in time order among the chat, and not above the chat in the question bubble.
        Assert.Single(TextsIn(t.Window.InboxPageContent!), text => text.Contains(AskedText));
        Assert.DoesNotContain(Inside(t.Window.InboxPageContent!).OfType<Border>(), b => Equals(b.Tag, TasksWindow.QuestionBubbleTag));
        Assert.Single(Inside(t.Window.InboxPageContent!).OfType<StackPanel>(), p => Equals(p.Tag, TasksWindow.AnswerButtonsTag));
    });

    [Fact]
    public void The_cards_text_is_the_pages_reading_ink_at_normal_weight_never_orange() => StaThread.Run(() =>
    {
        var (t, _) = AskedAmongSessionItems();
        using var _ = t;

        var body = Inside(Card(t)).OfType<RichTextBox>().Single();
        var orange = FloatingBar.AskingOrange;
        var ink = Assert.IsType<SolidColorBrush>(body.Document.Foreground).Color;
        Assert.NotEqual(Color.FromRgb(orange.R, orange.G, orange.B), ink);
        Assert.Equal(((SolidColorBrush)InboxLook.ReadInk).Color, ink);
        Assert.NotEqual(FontWeights.SemiBold, body.Document.FontWeight);
        Assert.Equal(FontWeights.Normal, body.Document.FontWeight);
    });

    [Fact]
    // Task e4379ee9: across the whole chat the card "seems too wide". It fills a bubble's share (5 of 6) on the left, so it
    // stops where the bubbles around it stop and is never narrower than one of them.
    public void The_card_fills_a_bubbles_share_of_the_chat() => StaThread.Run(() =>
    {
        var (t, _) = AskedAmongSessionItems();
        using var _ = t;

        var card = Card(t);
        var chat = t.Window.StreamShown!;
        Assert.True(chat.ActualWidth > 100);
        Assert.InRange(card.ActualWidth, chat.ActualWidth * 5 / 6 - 2, chat.ActualWidth * 5 / 6 + 2);
        Assert.InRange(card.TranslatePoint(new Point(0, 0), chat).X, -2, 2);
        // A session's bubble is never wider than it.
        var message = Inside(chat).OfType<Border>().First(b => b.CornerRadius == new CornerRadius(12, 12, 12, 3));
        Assert.True(message.ActualWidth <= card.ActualWidth + 0.5);
    });

    [Fact]
    public void The_page_still_opens_at_the_end_of_the_chat() => StaThread.Run(() =>
    {
        var (t, _) = AskedAmongSessionItems();
        using var _ = t;
        var scroller = t.Window.InboxPageScroller!;

        // The card is above the session's later messages now, so on this long page it is above the fold; the page itself
        // opens at the end, where the newest message is.
        Assert.True(scroller.ScrollableHeight > 0);
        Assert.True(scroller.VerticalOffset >= scroller.ScrollableHeight - 1);
        var card = Card(t);
        Assert.True(BottomIn(card, scroller) < TopIn(ChatBodies(t, card).Last(), scroller) + 0.5);
    });

    [Fact]
    public void Scrolled_up_to_read_the_history_nothing_is_docked_for_the_question() => StaThread.Run(() =>
    {
        var (t, _) = AskedAmongSessionItems();
        using var _ = t;
        var scroller = t.Window.InboxPageScroller!;

        scroller.ScrollToHome();
        t.Window.UpdateLayout();

        Assert.Single(Cards(t));
        var docked = Inside(t.Window.InboxPageContent!).OfType<StackPanel>().Single(p => Equals(p.Tag, TasksWindow.DockedAreaTag));
        Assert.DoesNotContain(TextsIn(docked), text => text.Contains(AskedText) || text.Contains("CLAUDE ASKS"));
        Assert.DoesNotContain(Inside(docked).OfType<FrameworkElement>(), e => Equals(e.Tag, TasksWindow.LiveQuestionTag)
            || Equals(e.Tag, TasksWindow.AnswerButtonsTag));
    });

    // The chat's text boxes in the order they are drawn, with where each one stands.
    static List<(string Text, double Top)> ChatLines(Board t)
    {
        var scroller = t.Window.InboxPageScroller!;
        return Inside(scroller).OfType<RichTextBox>().Where(b => b.IsReadOnly).Select(b => (TextOf(b), TopIn(b, scroller))).ToList();
    }

    // The question's own comment is at its place in time order, above what was written after it, drawn once in the chat.
    static void AssertQuestionAtItsPlace(Board t)
    {
        var lines = ChatLines(t);
        var asked = Assert.Single(lines, line => line.Text.Contains(AskedText));
        Assert.True(asked.Top < lines.Single(line => line.Text.Contains("Note 1")).Top);
        Assert.True(asked.Top > lines.Single(line => line.Text.Contains("A message from before the ask")).Top);
    }

    // The session says it has the answer (`task answered`): the question is not the one the task waits on any more, and it stays
    // in the chat at its own place, as a past question's card (a user, 2026-12-10: "I answered and that card is completely gone").
    [Fact]
    public void An_answered_question_stays_in_the_chat_as_a_past_card_at_its_own_place_without_buttons() => StaThread.Run(() =>
    {
        var (t, _) = AskedAmongSessionItems();
        using var _ = t;

        t.Tasks.Answered("s1");
        t.Window.UpdateLayout();

        Assert.Empty(Cards(t));
        var card = Assert.Single(PastCards(t));
        Assert.Contains("CLAUDE ASKED", TextsIn(card));
        Assert.DoesNotContain("CLAUDE ASKS", TextsIn(t.Window.InboxPageContent!));
        Assert.Contains(TextsIn(card), text => text.Contains(AskedText));
        Assert.DoesNotContain(Inside(t.Window.InboxPageContent!).OfType<StackPanel>(), p => Equals(p.Tag, TasksWindow.AnswerButtonsTag));
        // The page's reading ink at normal weight, as the live card's text is: the question is told by its frame and caption.
        var body = Inside(card).OfType<RichTextBox>().Single();
        var orange = FloatingBar.AskingOrange;
        var ink = Assert.IsType<SolidColorBrush>(body.Document.Foreground).Color;
        Assert.NotEqual(Color.FromRgb(orange.R, orange.G, orange.B), ink);
        Assert.Equal(FontWeights.Normal, body.Document.FontWeight);
        // No margin of its own: it stands among the bubbles.
        Assert.Equal(new Thickness(0), card.Margin);
        AssertQuestionAtItsPlace(t);
        var scroller = t.Window.InboxPageScroller!;
        Assert.True(TopIn(card, scroller) < ChatLines(t).Single(line => line.Text.Contains("Note 1")).Top);
    });

    [Fact]
    public void A_settled_question_is_a_dimmed_past_card_at_its_own_place() => StaThread.Run(() =>
    {
        var (t, id) = AskedAmongSessionItems();
        using var _ = t;
        var asked = t.Tasks.Board.Tasks.Single(x => x.Id == id).Comments.Single(c => c.Markdown == AskedText);

        t.Window.Actions!.SettleComment(asked.Id, true);
        t.Window.UpdateLayout();

        Assert.Empty(Cards(t));
        var card = Assert.Single(PastCards(t));
        Assert.Contains("CLAUDE ASKED", TextsIn(card));
        // Dimmed as every settled comment is on its task's page (task 5ee182cf).
        Assert.Equal(0.55, OpacityAround(card, t.Window.InboxPageScroller!), 2);
        AssertQuestionAtItsPlace(t);
    });

    // An earlier question that was answered, then a newer one: the earlier is a past card at its place in time order, the newer
    // is THE live card, at its own place too. Each is drawn once, in time order with the notes between and after them.
    [Fact]
    public void A_past_question_and_the_live_one_are_both_cards_in_time_order() => StaThread.Run(() =>
    {
        var t = Build(width: Wide);
        using var _ = t;
        var id = t.Tasks.Create("Ship the fix", t.Gepha, Session("s1")).Value.Id;
        Assert.True(t.Tasks.Ask(id, "Which branch first?", "s1", Answers).IsSuccess);
        t.Tasks.Answered("s1");
        Assert.True(t.Tasks.Comment(id, "s1", "Note 1\n\nA note written after the first question.").IsSuccess);
        Assert.True(t.Tasks.Ask(id, AskedText, "s1", Answers).IsSuccess);
        Assert.True(t.Tasks.Comment(id, "s1", "Note 2\n\nA note written after the second question.").IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        Click(LineOf(t.Window, id));
        t.Window.UpdateLayout();
        var scroller = t.Window.InboxPageScroller!;

        var past = Assert.Single(PastCards(t));
        var live = Card(t);
        Assert.Contains("CLAUDE ASKED", TextsIn(past));
        Assert.Contains(TextsIn(past), text => text.Contains("Which branch first?"));
        Assert.Contains("CLAUDE ASKS", TextsIn(live));
        Assert.Contains(TextsIn(live), text => text.Contains(AskedText));
        Assert.DoesNotContain(TextsIn(past), text => text.Contains(AskedText));
        // Their places in time: the past card, the note written after it, the live card, the note written after that.
        var note = Inside(scroller).OfType<RichTextBox>().Single(b => TextOf(b).Contains("A note written after the first question"));
        var last = Inside(scroller).OfType<RichTextBox>().Single(b => TextOf(b).Contains("A note written after the second question"));
        Assert.True(BottomIn(past, scroller) <= TopIn(note, scroller) + 0.5);
        Assert.True(BottomIn(note, scroller) <= TopIn(live, scroller) + 0.5);
        Assert.True(BottomIn(live, scroller) <= TopIn(last, scroller) + 0.5);
        // Only the live card has the answer buttons.
        Assert.Empty(Inside(past).OfType<StackPanel>().Where(p => Equals(p.Tag, TasksWindow.AnswerButtonsTag)));
        Assert.Single(Inside(t.Window.InboxPageContent!).OfType<StackPanel>(), p => Equals(p.Tag, TasksWindow.AnswerButtonsTag));
    });

    [Fact]
    public void A_past_card_fills_a_bubbles_share_of_the_chat() => StaThread.Run(() =>
    {
        var (t, _) = AskedAmongSessionItems();
        using var _ = t;

        t.Tasks.Answered("s1");
        t.Window.UpdateLayout();

        var card = Assert.Single(PastCards(t));
        var chat = t.Window.StreamShown!;
        Assert.True(chat.ActualWidth > 100);
        Assert.InRange(card.ActualWidth, chat.ActualWidth * 5 / 6 - 2, chat.ActualWidth * 5 / 6 + 2);
    });

    // Only a task's own page draws cards: the List's thread keeps its bubbles, for a past question as for the live one.
    [Fact]
    public void Under_a_List_line_a_past_question_is_a_bubble_and_no_card() => StaThread.Run(() =>
    {
        var t = Build(width: Wide);
        using var _ = t;
        var id = t.Tasks.Create("Ship the fix", t.Gepha, Session("s1")).Value.Id;
        // A question a newer one replaced is settled, so the List folds it away; unfolded, it is a plain bubble.
        Assert.True(t.Tasks.Ask(id, "Which branch first?", "s1", Answers).IsSuccess);
        Assert.True(t.Tasks.Ask(id, AskedText, "s1", Answers).IsSuccess);
        t.Controller.Show();
        Click(LineOf(t.Window, id));
        Click(SettledFold(t));
        t.Window.UpdateLayout();

        Assert.Null(t.Window.InboxPageContent);
        Assert.Contains(TextsIn(t.Window), text => text.Contains("Which branch first?"));
        Assert.DoesNotContain(Inside(t.Window).OfType<FrameworkElement>(), e =>
            Equals(e.Tag, TasksWindow.LiveQuestionTag) || Equals(e.Tag, TasksWindow.PastQuestionTag));
        Assert.DoesNotContain("CLAUDE ASKED", TextsIn(t.Window));
    });

    // A deploy hand-over (task 1565789d) is not a question: no card, its comment where it was and as it was.
    [Fact]
    public void A_deploy_hand_over_gets_no_card() => StaThread.Run(() =>
    {
        var t = Build(width: Wide);
        using var _ = t;
        var id = t.Tasks.Create("Ship the fix", t.Gepha, Session("s1")).Value.Id;
        Assert.True(t.Tasks.Ask(id, "Redeploy the portal stack in Portainer", "s1", deploy: true).IsSuccess);
        Assert.True(t.Tasks.Comment(id, "s1", "A later note").IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        Click(LineOf(t.Window, id));
        t.Window.UpdateLayout();

        Assert.Empty(Cards(t));
        Assert.DoesNotContain("CLAUDE ASKS", TextsIn(t.Window.InboxPageContent!));
        // Its comment is in the chat, in time order, before the note after it, once.
        Assert.Single(TextsIn(t.Window.InboxPageContent!), text => text.Contains("Redeploy the portal stack"));
        var scroller = t.Window.InboxPageScroller!;
        var bodies = Inside(scroller).OfType<RichTextBox>().Where(b => b.IsReadOnly).ToList();
        var texts = bodies.Select(TextOf).ToList();
        Assert.True(TopIn(bodies[texts.FindIndex(x => x.Contains("Redeploy"))], scroller)
            < TopIn(bodies[texts.FindIndex(x => x.Contains("A later note"))], scroller));
    });

    // A question the chat does not carry is drawn above the chat in its own bubble (PageBody), never as a card as well.
    [Fact]
    public void A_question_the_chat_does_not_carry_is_the_bubble_above_the_chat_and_no_card() => StaThread.Run(() =>
    {
        var (t, _) = AnswerPage(Maybe<string>.None);
        using var __ = t;

        Assert.Contains(Inside(t.Window.InboxPageContent!).OfType<Border>(), b => Equals(b.Tag, TasksWindow.QuestionBubbleTag));
        Assert.Empty(Cards(t));
    });

    // Settle stays reachable on the card, from the line under it (Ruling 62).
    [Fact]
    public void The_card_has_its_own_line_with_a_Settle_button() => StaThread.Run(() =>
    {
        var (t, _) = AskedAmongSessionItems();
        using var _ = t;
        var card = Card(t);

        // The comment's row: the nearest parent of the card that also holds the author's name.
        var row = Enumerable.Range(0, 10).Aggregate((DependencyObject)card, (node, _) =>
            Inside(node).OfType<TextBlock>().Any(b => Equals(b.Tag, ChatThread.AuthorTag)) ? node : LogicalTreeHelper.GetParent(node));
        Assert.Contains(Inside(row).OfType<TextBlock>(), b => Equals(b.Tag, ChatThread.AuthorTag) && b.Text == "Claude");
        Assert.True(HasButtonNamed(row, "Settle comment"));
        // At its place in time order it carries its plain time, as every bubble does: its day is the day line above it, so the
        // line has no "Today " in front of the time.
        var asked = t.Tasks.Board.Tasks.Single().Comments.Single(c => c.Asks);
        Assert.Contains(Inside(row).OfType<TextBlock>(), b => b.Text == asked.At.ToLocalTime().ToString("HH:mm"));
        Assert.DoesNotContain(Inside(row).OfType<TextBlock>(), b => b.Text.Contains("Today", StringComparison.Ordinal)
            || b.Text.Contains("Yesterday", StringComparison.Ordinal));
    });

    // No margin of its own: it stands among the bubbles as any bubble does, neither apart nor tucked in.
    [Fact]
    public void The_live_card_has_no_margin_of_its_own() => StaThread.Run(() =>
    {
        var (t, _) = AskedAmongSessionItems();
        using var _ = t;

        Assert.Equal(new Thickness(0), Card(t).Margin);
        var row = Enumerable.Range(0, 10).Aggregate((DependencyObject)Card(t), (node, _) =>
            Inside(node).OfType<TextBlock>().Any(b => Equals(b.Tag, ChatThread.AuthorTag)) ? node : LogicalTreeHelper.GetParent(node));
        Assert.Equal(new Thickness(0), ((FrameworkElement)row).Margin);
    });

    // The card's answer buttons work where the card stands, and the answer lands below the card, as a reply does in any chat.
    [Fact]
    public void An_answer_clicked_on_the_live_card_posts_a_reply_that_stands_below_the_card() => StaThread.Run(() =>
    {
        var (t, id) = AskedAmongSessionItems();
        using var _ = t;

        Click(ButtonNamed(Inside(Card(t)).OfType<StackPanel>().Single(p => Equals(p.Tag, TasksWindow.AnswerButtonsTag)), Answers[1]));
        Assert.Contains(t.Tasks.Board.Tasks.Single(x => x.Id == id).Comments, c => c.Markdown == Answers[1] && c.SessionId.HasNoValue);
        // The question is still the one the task waits on until its session says it has the answer; the reply stands below it.
        t.Window.UpdateLayout();
        var scroller = t.Window.InboxPageScroller!;
        var card = Card(t);
        var reply = Inside(scroller).OfType<RichTextBox>().Single(b => TextOf(b).Trim() == Answers[1]);
        Assert.True(TopIn(reply, scroller) >= BottomIn(card, scroller) - 0.5);
        Assert.Single(Inside(t.Window.InboxPageContent!).OfType<StackPanel>(), p => Equals(p.Tag, TasksWindow.AnswerButtonsTag));
    });
}
