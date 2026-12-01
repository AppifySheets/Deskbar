using System.Windows;
using Deskbar.Core.Persistence;

namespace Deskbar.Windows.Tests;

// Deskbar task de17bc89, Petre: "open tasks should return to their places after deskbar is restarted". The task windows
// open when the app is left are listed in AppState.OpenTaskWindows, each with its own place, and a start reopens them
// there (TasksBoard.RestoreWindows). These tests have no desktops: PutTaskWindowBack and WorkspaceOfWindow are left
// unset, so a window stays where it opens and no workspace is ever read from a desktop.
public partial class TasksBoardTests
{
    // Two windows open as the app shuts down: both are listed, and the closes that follow (the app's, not Petre's) leave
    // the list alone, so the next start finds both.
    [Fact]
    public void Task_windows_open_at_shutdown_stay_listed_for_the_next_start() => StaThread.Run(() =>
    {
        using var t = Build();
        var first = t.Tasks.AddNote("Ship the release", t.Gepha).Value.Id;
        var second = t.Tasks.AddNote("Write the notes", t.Gepha).Value.Id;
        Assert.True(t.Controller.OpenWindow(first).IsSuccess);
        Assert.True(t.Controller.OpenWindow(second).IsSuccess);

        t.Controller.Shutdown();

        Assert.Equal(new[] { first, second }.Order(), t.Harness.Manager.State.OpenTaskWindows.Select(w => w.Task).Order());
        Assert.False(t.Controller.HasWindow(first));
    });

    // A window Petre closes himself does not come back; the one left open still does.
    [Fact]
    public void A_task_window_closed_by_hand_is_not_reopened() => StaThread.Run(() =>
    {
        using var t = Build();
        var first = t.Tasks.AddNote("Ship the release", t.Gepha).Value.Id;
        var second = t.Tasks.AddNote("Write the notes", t.Gepha).Value.Id;
        Assert.True(t.Controller.OpenWindow(first).IsSuccess);
        Assert.True(t.Controller.OpenWindow(second).IsSuccess);

        t.Controller.WindowOf(first)!.Close();

        Assert.Equal([second], t.Harness.Manager.State.OpenTaskWindows.Select(w => w.Task).ToList());
        t.Controller.Shutdown();
        Assert.Equal([second], t.Harness.Manager.State.OpenTaskWindows.Select(w => w.Task).ToList());
    });

    // Each window keeps its OWN place in the list, not the one place new windows open at: a window moved after another
    // opened does not drag the other's entry along.
    [Fact]
    public void Each_open_task_window_is_listed_at_its_own_place() => StaThread.Run(() =>
    {
        using var t = Build();
        var first = t.Tasks.AddNote("Ship the release", t.Gepha).Value.Id;
        var second = t.Tasks.AddNote("Write the notes", t.Gepha).Value.Id;
        Assert.True(t.Controller.OpenWindow(first).IsSuccess);
        Assert.True(t.Controller.OpenWindow(second).IsSuccess);
        var moved = t.Controller.WindowOf(second)!;
        var leftBefore = t.Harness.Manager.State.OpenTaskWindows.Single(w => w.Task == second).Place.Left;
        moved.Left += 37;
        // A drag ends with WM_EXITSIZEMOVE, which is what saves (TaskDetailWindow.Hook); a minimize does too (StateChanged).
        moved.WindowState = WindowState.Minimized;

        var listed = t.Harness.Manager.State.OpenTaskWindows.ToDictionary(w => w.Task);
        Assert.Equal(t.Controller.WindowOf(first)!.Place()!.Value.Place, listed[first].Place);
        Assert.Equal(moved.Place()!.Value.Place, listed[second].Place);
        // The move itself was recorded, not only the window's place at some moment.
        Assert.True(listed[second].Place.Left > leftBefore);
        Assert.NotEqual(listed[first].Place, listed[second].Place);
        Assert.False(listed[first].Minimized);
        Assert.True(listed[second].Minimized);
        t.Controller.Shutdown();
    });

    // The start: every listed window whose task still exists opens at its place, without taking the keyboard, minimized
    // when it was; one whose task was deleted meanwhile is dropped from the list.
    [Fact]
    public void A_start_reopens_the_listed_task_windows_at_their_places() => StaThread.Run(() =>
    {
        using var t = Build();
        var first = t.Tasks.AddNote("Ship the release", t.Gepha).Value.Id;
        var second = t.Tasks.AddNote("Write the notes", t.Gepha).Value.Id;
        var gone = Guid.NewGuid();
        // Both larger than the window's MinWidth and MinHeight (520 x 360 DIP) at any scale up to 175%, which Windows
        // would otherwise enforce on the rectangle: 700 px came back 780 at 150%.
        var place = new TaskWindowState(120, 140, 1120, 900, Maximized: false);
        var other = new TaskWindowState(300, 200, 1300, 960, Maximized: false);
        Assert.True(t.Harness.Manager.SaveOpenTaskWindows(
        [
            new OpenTaskWindow(first, place, t.Gepha, Minimized: false),
            new OpenTaskWindow(second, other, null, Minimized: true),
            new OpenTaskWindow(gone, place, null, Minimized: false),
        ]).IsSuccess);

        t.Controller.RestoreWindows();

        var reopened = t.Controller.WindowOf(first)!;
        Assert.Equal(place, reopened.Place()!.Value.Place);
        Assert.False(reopened.ShowActivated);
        Assert.Equal(WindowState.Normal, reopened.WindowState);
        var minimized = t.Controller.WindowOf(second)!;
        Assert.Equal(other, minimized.Place()!.Value.Place);
        Assert.Equal(WindowState.Minimized, minimized.WindowState);
        Assert.False(t.Controller.HasWindow(gone));
        // The list as it was, less the deleted task's window; the saved workspace is kept though no desktop says so here.
        Assert.Equal(
        [
            new OpenTaskWindow(first, place, t.Gepha, Minimized: false),
            new OpenTaskWindow(second, other, null, Minimized: true),
        ], t.Harness.Manager.State.OpenTaskWindows);
        t.Controller.Shutdown();
    });
}
