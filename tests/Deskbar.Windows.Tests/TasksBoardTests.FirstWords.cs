using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// THE USER'S OWN WORDS AS THE PAGE'S FIRST MESSAGE (task e487e2e6, TasksWindow.FirstWords.cs): a session shortened the
// title the user typed, and the words he typed are drawn as his message at the top of the page, above the description.
public partial class TasksBoardTests
{
    const string Request = "Please look at why the tasks panel jumps when I open a long chat, and then fix it";

    // Where an element sits among everything the page draws, top to bottom (a pre-order walk of its tree).
    static int PlaceOf(object page, Func<object, bool> element) => Inside(page).ToList().FindIndex(e => element(e));

    static bool IsFirstWords(object element) => element is FrameworkElement { Tag: TasksWindow.FirstWordsTag };

    [Fact]
    public void The_page_draws_the_words_a_rename_replaced_as_the_first_thing_above_the_description() => StaThread.Run(() =>
    {
        using var t = Build(width: 460);
        var id = t.Tasks.Create(Request, t.Gepha, Session("s1")).Value.Id;
        t.Tasks.Describe(id, "What to try, in **full**.");
        Assert.True(t.Tasks.Comment(id, "s1", "On it.").IsSuccess);
        Assert.True(t.Tasks.Rename(id, "Panel jumps on long chats").IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(id);
        t.Window.UpdateLayout();

        var page = t.Window.InboxPageContent!;
        var bubble = Inside(page).OfType<FrameworkElement>().Single(IsFirstWords);
        // His words, whole, in a bubble signed "you" like a comment of his.
        Assert.Contains(Request, TextOf(BoxWith(bubble, "tasks panel jumps")));
        Assert.Contains(Inside(bubble).OfType<TextBlock>(), b => Equals(b.Tag, ChatThread.AuthorTag) && b.Text == "you");
        // The first of the page's body: above the description and above the session's comment.
        var first = PlaceOf(page, e => ReferenceEquals(e, bubble));
        Assert.True(first >= 0);
        Assert.True(first < PlaceOf(page, e => e is RichTextBox b && Equals(b.Tag, "task-description")));
        Assert.True(first < PlaceOf(page, e => e is RichTextBox b && TextOf(b).Contains("On it.")));
        // Not a comment of the board's: nothing to edit or settle on it.
        Assert.False(HasNamed(bubble, "Settle comment"));
        Assert.False(HasNamed(bubble, "Edit comment"));
        // The title in the header is the short one, and the words are drawn once.
        Assert.Equal("Panel jumps on long chats", t.Tasks.Board.Tasks.Single(x => x.Id == id).Title);
        Assert.Single(Inside(page).OfType<FrameworkElement>(), IsFirstWords);
    });

    [Fact]
    public void A_page_of_a_task_nothing_replaced_draws_no_first_words() => StaThread.Run(() =>
    {
        using var t = Build(width: 460);
        var id = t.Tasks.Create("Review the diff", t.Gepha, Session("s1")).Value.Id;
        t.Tasks.Describe(id, "A description.");
        // A note nobody started a session on, renamed to fix a typo: nothing is kept for it either.
        var note = t.Tasks.AddNote("Dishwaher tablets", t.Gepha).Value.Id;
        Assert.True(t.Tasks.Rename(note, "Dishwasher tablets").IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);

        foreach (var shown in new[] { id, note })
        {
            t.Controller.ShowTask(shown);
            t.Window.UpdateLayout();
            Assert.DoesNotContain(Inside(t.Window.InboxPageContent!).OfType<FrameworkElement>(), IsFirstWords);
        }
    });
}
