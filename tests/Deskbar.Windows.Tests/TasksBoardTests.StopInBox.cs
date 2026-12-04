using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// STOP SITS RIGHT BEFORE SEND (task e58a63c4; the owner: "it should sit next to the send, on the right"). While the task's
// Claude has a turn to stop, the comment box carries Stop inside its rounded field, between the text and send; it is
// neither in the row at the top of the thread nor beside Open Claude left of the box. With no turn to stop there is none.
public partial class TasksBoardTests
{
    [Fact]
    public void Stop_sits_inside_the_docked_box_right_before_send_and_stops_the_turn() => StaThread.Run(() =>
    {
        var stopped = new List<Guid>();
        using var t = Build(width: 460,
            sessionsOf: task => task.Sessions.Select(s => new SessionView(s.Id, s.Joined, SessionState.Idle)).ToArray(),
            workingOf: _ => 1, stopsClaude: _ => true, stopClaude: task => { stopped.Add(task.Id); return Result.Success(); });
        var id = PageTaskWithLongChat(t);
        var page = (UIElement)t.Window.InboxPageContent!;
        var frame = DockedBoxFrame(t);
        var field = Inside(frame).OfType<Border>().First(b => b.CornerRadius.TopLeft == 15);
        var stop = ButtonNamed(field, TasksWindow.StopClaudeText);
        var send = ButtonNamed(field, "Post comment");
        var box = t.Window.CommentBoxOf(id)!;

        // Inside the field, right of the text, left of send, and on send's line.
        Assert.True(PlaceIn(box, page).X + box.ActualWidth <= PlaceIn(stop, page).X);
        Assert.True(PlaceIn(stop, page).X + stop.ActualWidth <= PlaceIn(send, page).X);
        Assert.Equal(PlaceIn(send, page).Y + send.ActualHeight / 2, PlaceIn(stop, page).Y + stop.ActualHeight / 2, 1);
        // Once on the page: not in the top row, and only once in the docked frame (not beside Open Claude too).
        Assert.DoesNotContain(TasksWindow.StopClaudeText, PageRow(t).Children.OfType<Button>().Select(AutomationProperties.GetName));
        Assert.Single(Inside(frame).OfType<Button>(), b => AutomationProperties.GetName(b) == TasksWindow.StopClaudeText);

        Click(stop);
        Assert.Equal([id], stopped);
    });

    [Fact]
    public void With_no_turn_to_stop_the_box_has_no_stop() => StaThread.Run(() =>
    {
        using var t = Build(width: 460,
            sessionsOf: task => task.Sessions.Select(s => new SessionView(s.Id, s.Joined, SessionState.Idle)).ToArray(),
            workingOf: _ => 0, stopsClaude: _ => true, stopClaude: _ => Result.Success());
        PageTaskWithLongChat(t);

        Assert.False(HasButtonNamed(DockedBoxFrame(t), TasksWindow.StopClaudeText));
        Assert.True(HasButtonNamed(DockedBoxFrame(t), "Post comment"));
        // The tick stays under the box all the same (task b237f02f): ticked, an idle session is restarted with the comment.
        Assert.True(HasButtonNamed(DockedBoxFrame(t), TasksWindow.StopAndSendText));
    });
}
