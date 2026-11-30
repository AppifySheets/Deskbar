using System.Windows.Controls;
using Deskbar.App;
using Deskbar.Core.Persistence;

namespace Deskbar.Windows.Tests;

// "Open a started task in its own window" (TasksPanelState.StartedTaskStaysInPanel; ManageWindow.StartedTask.cs, Deskbar
// task bf20f870): ticked by default, opening Manage writes nothing, a change reaches the manager, and the box follows the
// tasks box. What the start then does (window or tasks panel) is TasksBoardTests.
public partial class ManageSettingsTabTests
{
    [Fact]
    public void The_started_task_window_box_is_ticked_by_default_and_saves_the_choice() => StaThread.Run(() =>
    {
        var manager = Built(AppState.Empty);
        var pulses = 0;
        using var _ = manager.StateChanged.Subscribe(_ => pulses++);
        var window = new ManageWindow(manager, compatibilityMode: false);

        Assert.True(Box(window, "StartedTaskWindow").IsEnabled);
        Assert.True(Box(window, "StartedTaskWindow").IsChecked);
        Assert.Equal(0, pulses);
        Assert.Null(manager.State.TasksPanel);

        Box(window, "StartedTaskWindow").IsChecked = false;
        Assert.False(manager.State.StartedTaskInWindow);
        Assert.True(manager.State.TasksPanel?.StartedTaskStaysInPanel);
        Box(window, "StartedTaskWindow").IsChecked = true;
        Assert.True(manager.State.StartedTaskInWindow);
        Assert.False(manager.State.TasksPanel?.StartedTaskStaysInPanel);
        window.Close();
    });

    [Fact]
    public void A_stored_unticking_opens_the_started_task_window_box_unticked() => StaThread.Run(() =>
    {
        var manager = Built(AppState.Empty with { TasksPanel = TasksPanelState.Default with { StartedTaskStaysInPanel = true } });
        var pulses = 0;
        using var _ = manager.StateChanged.Subscribe(_ => pulses++);
        var window = new ManageWindow(manager, compatibilityMode: false);

        Assert.True(Box(window, "StartedTaskWindow").IsEnabled);
        Assert.False(Box(window, "StartedTaskWindow").IsChecked);
        Assert.Equal(0, pulses);
        window.Close();
    });

    // It follows the tasks box as the resume box does: greyed and unticked while sessions do not keep tasks (an add box starts
    // nothing then), the stored choice kept, so ticking the tasks box again brings it back as it was.
    [Fact]
    public void The_started_task_window_box_follows_the_claude_tasks_box() => StaThread.Run(() =>
    {
        var manager = Built(AppState.Empty with { TasksPanel = TasksPanelState.Default with { StartedTaskStaysInPanel = true } });
        var window = new ManageWindow(manager, compatibilityMode: false);

        Box(window, "ClaudeTasks").IsChecked = false;
        Assert.False(Box(window, "StartedTaskWindow").IsEnabled);
        Assert.False(Box(window, "StartedTaskWindow").IsChecked);
        Assert.True(manager.State.TasksPanel?.StartedTaskStaysInPanel);

        Box(window, "ClaudeTasks").IsChecked = true;
        Assert.True(Box(window, "StartedTaskWindow").IsEnabled);
        Assert.False(Box(window, "StartedTaskWindow").IsChecked);
        Assert.True(manager.State.TasksPanel?.StartedTaskStaysInPanel);

        // With the choice at its default, greyed shows unticked and writes nothing.
        var other = Built(AppState.Empty with { NoClaudeTasks = true });
        var greyed = new ManageWindow(other, compatibilityMode: false);
        Assert.False(Box(greyed, "StartedTaskWindow").IsEnabled);
        Assert.False(Box(greyed, "StartedTaskWindow").IsChecked);
        Assert.True(other.State.StartedTaskInWindow);
        Assert.Null(other.State.TasksPanel);
        greyed.Close();
        window.Close();
    });
}
