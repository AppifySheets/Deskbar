using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Controls;
using Deskbar.App;

namespace Deskbar.Windows.Tests;

// SCROLL TO THE END (TasksWindow.ScrollToEnd.cs, task 6230c46b): a round button in the middle at the bottom of a task's page
// chat, shown only while the chat is scrolled away from its end, takes it back to its end in one click.
public partial class TasksBoardTests
{
    static Button ScrollToEndButton(Board t) =>
        Inside(t.Window.InboxPageContent!).OfType<Button>().Single(b => Equals(b.Tag, TasksWindow.ScrollToEndTag));

    [Fact]
    public void The_scroll_to_end_button_hides_at_the_end_and_shows_once_scrolled_up() => StaThread.Run(() =>
    {
        using var t = Build(width: 460);
        PageTaskWithLongChat(t);
        var scroller = t.Window.InboxPageScroller!;
        var button = ScrollToEndButton(t);

        // The page opens at its end: nothing to scroll to.
        Assert.NotEqual(Visibility.Visible, button.Visibility);

        scroller.ScrollToVerticalOffset(0);
        t.Window.UpdateLayout();
        Assert.Equal(Visibility.Visible, button.Visibility);
        // Not part of what scrolls: laid over the scroller, not inside it.
        Assert.DoesNotContain(button, Inside(scroller));
    });

    [Fact]
    public void The_scroll_to_end_button_sits_centred_at_the_bottom_of_the_chat() => StaThread.Run(() =>
    {
        using var t = Build(width: 460);
        PageTaskWithLongChat(t);
        var scroller = t.Window.InboxPageScroller!;
        scroller.ScrollToVerticalOffset(0);
        t.Window.UpdateLayout();
        var button = ScrollToEndButton(t);

        var at = button.TranslatePoint(new Point(0, 0), scroller);
        var middle = at.X + button.ActualWidth / 2;
        Assert.Equal(scroller.ActualWidth / 2, middle, 0);
        var bottomGap = scroller.ActualHeight - (at.Y + button.ActualHeight);
        Assert.InRange(bottomGap, 0, 24);
    });

    [Fact]
    public void Pressing_scroll_to_end_takes_the_chat_to_its_end_and_hides_the_button() => StaThread.Run(() =>
    {
        using var t = Build(width: 460);
        PageTaskWithLongChat(t);
        var scroller = t.Window.InboxPageScroller!;
        scroller.ScrollToVerticalOffset(0);
        t.Window.UpdateLayout();
        var button = ScrollToEndButton(t);

        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        t.Window.UpdateLayout();

        Assert.Equal(scroller.ScrollableHeight, scroller.VerticalOffset, 1);
        Assert.NotEqual(Visibility.Visible, button.Visibility);
    });
}
