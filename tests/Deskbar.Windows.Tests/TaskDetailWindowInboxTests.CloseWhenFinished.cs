using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// "CLOSE WHEN FINISHED" IN A TASK'S OWN WINDOW (Deskbar task 604c3fc6, the user: "selecting 'close when done' makes window
// go blank for a few seconds; and i can't unselect it"). Two faults, one test each:
//   * the press ran the panel's "back to the list", and a window's page has no list behind it, so the window went blank
//     until the next change on the board drew the page again;
//   * the mark was not part of the page's redraw signature, so Keep open cleared it on the board and drew nothing: the
//     button stayed blue and every further press asked for what was already done.
public partial class TaskDetailWindowInboxTests
{
    [Fact]
    public void Close_when_finished_in_the_window_keeps_the_page_and_turns_the_button_to_keep_open() => StaThread.Run(() =>
    {
        using var t = Build(working: true);
        var id = t.Tasks.Create("Hosted tasks", t.Sparrow, Session("s1")).Value.Id;
        var (window, page) = Open(t, id);

        Click(window, TasksWindow.CloseWhenFinishedText);

        Assert.True(t.Tasks.Board.Find(id.ToString()).Value.CloseWhenFinished);
        // Still the task's page, not an emptied one: its comment box and the button, now Keep open, are on it.
        Assert.NotNull(page.CommentBoxOf(id));
        Assert.True(HasButtonNamed(window, TasksWindow.KeepOpenText));
        Assert.False(HasButtonNamed(window, TasksWindow.CloseWhenFinishedText));
    });

    [Fact]
    public void Keep_open_in_the_window_takes_the_mark_back_and_the_button_follows() => StaThread.Run(() =>
    {
        using var t = Build(working: true);
        var id = t.Tasks.Create("Hosted tasks", t.Sparrow, Session("s1")).Value.Id;
        var (window, _) = Open(t, id);
        Click(window, TasksWindow.CloseWhenFinishedText);

        Click(window, TasksWindow.KeepOpenText);

        Assert.False(t.Tasks.Board.Find(id.ToString()).Value.CloseWhenFinished);
        Assert.True(HasButtonNamed(window, TasksWindow.CloseWhenFinishedText));
        Assert.False(HasButtonNamed(window, TasksWindow.KeepOpenText));
    });
    // ON AN IDLE TASK TOO (Deskbar task 8a32d629, the user: "close when done button isn't always visible", on a page whose
    // last message was sent and not read yet). No turn runs, so there is no Stop, and the button stands alone before send.
    [Fact]
    public void Close_when_finished_shows_on_an_idle_claude_task() => StaThread.Run(() =>
    {
        using var t = Build(working: false);
        var id = t.Tasks.Create("Hosted tasks", t.Sparrow, Session("s1")).Value.Id;
        var (window, _) = Open(t, id);

        Assert.True(HasButtonNamed(window, TasksWindow.CloseWhenFinishedText));
    });
}
