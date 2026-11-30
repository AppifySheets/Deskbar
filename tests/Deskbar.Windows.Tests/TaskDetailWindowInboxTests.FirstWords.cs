using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

public partial class TaskDetailWindowInboxTests
{
    // Task e487e2e6: a task's own window, with the Inbox on, shows the very page the panel shows (TasksWindow.PageBody), so the
    // words the user typed before a session shortened the title are its first bubble there too, with no second drawing.
    // With the Inbox off the window is the old one, which has no page and so no such bubble.
    [Fact]
    public void The_window_shows_the_words_a_rename_replaced_as_its_first_bubble() => StaThread.Run(() =>
    {
        using var t = Build();
        const string request = "Please look at why the tasks panel jumps when I open a long chat, and then fix it";
        var id = t.Tasks.Create(request, t.Sparrow, Session("s1")).Value.Id;
        Assert.True(t.Tasks.Describe(id, "What to try.").IsSuccess);
        Assert.True(t.Tasks.Rename(id, "Panel jumps").IsSuccess);

        var (window, _) = Open(t, id);

        var bubble = Inside(window).OfType<FrameworkElement>().Single(e => Equals(e.Tag, TasksWindow.FirstWordsTag));
        Assert.Contains(Inside(bubble).OfType<RichTextBox>(), b => new TextRange(b.Document.ContentStart, b.Document.ContentEnd).Text.Contains(request));
    });
}
