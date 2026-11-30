using CSharpFunctionalExtensions;
using System.Windows;

namespace Deskbar.App;

// "Open a started task in its own window" (Deskbar task bf20f870; TasksPanelState.StartedTaskStaysInPanel, stored as the
// unticking). Where an add box's start (Enter, or the play button) shows the task: ticked, the default, its own window
// (task 2d3ccb8d, Petre's choice); unticked, the tasks panel on the task (TasksBoard.ShowStartedTask). It first stood in the
// tasks panel's Filter sheet, where a contributor looked for it in Manage's settings and did not find it.
//
// It follows the tasks box the way the resume and permission boxes do: usable and showing the stored choice while sessions
// keep tasks, greyed and unticked while they do not (an add box starts nothing then, ClaudeTaskActions), greyed first so the
// untick is not taken as a choice. TasksBoard reads the choice at each start, so a change needs no state pulse of its own.
public partial class ManageWindow
{
    void ShowStartedTaskWindow()
    {
        StartedTaskWindow.IsEnabled = manager.State.ClaudeTasksInEffect;
        StartedTaskWindow.IsChecked = manager.State.ClaudeTasksInEffect && manager.State.StartedTaskInWindow;
    }

    // SetStartedTaskInWindow ignores an unchanged value, so ShowStartedTaskWindow ticking the box writes nothing.
    void OnStartedTaskWindowToggled(object s, RoutedEventArgs e)
    {
        if (!StartedTaskWindow.IsEnabled) return;
        manager.SetStartedTaskInWindow(StartedTaskWindow.IsChecked == true).TapError(Complain);
    }
}
