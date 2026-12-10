using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// THE PAGE'S MENU ACTIONS ON ITS HEADER (task 36df8809, TasksWindow.PageButtons.cs; Petre picked option A: "bring out some
// of those buttons outside the three dots"). A task's page shows the "⋯" menu's everyday actions as icon buttons right
// before "⋯", the one nearest "⋯" kept longest as the panel narrows. The thread's row leaves out what the header shows,
// and Claude's Stop and Reevaluate stand beside the docked Claude button.
public partial class TasksBoardTests
{
    static FitStrip PageStrip(Board t) =>
        Inside(t.Window.InboxPageContent!).OfType<FitStrip>().Single(s => Equals(s.Tag, TasksWindow.PageButtonsTag));

    // The names of the strip's buttons that show now, nearest "⋯" first, "⋯" left out.
    static string[] PageStripShown(Board t)
    {
        var strip = PageStrip(t);
        return strip.Children.OfType<Button>().Take(strip.Shown).Select(AutomationProperties.GetName).ToArray();
    }

    static Board OpenIdlePage(double width, out Guid id)
    {
        var t = Build(width: width, sessionsOf: task => task.Sessions.Select(s => new SessionView(s.Id, s.Joined, SessionState.Idle)).ToArray());
        id = InboxTasks(t).Idle;
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(id);
        t.Window.UpdateLayout();
        return t;
    }

    [Fact]
    public void A_wide_page_shows_every_action_beside_the_dots_and_its_thread_row_goes() => StaThread.Run(() =>
    {
        using var t = OpenIdlePage(Wide, out _);
        var shown = PageStripShown(t);
        Console.WriteLine($"MEASURED: {string.Join(", ", shown)}");

        Assert.Equal([TasksWindow.CloseTaskText, "Snooze", TasksWindow.PinToTopText, "Add subtask", TasksWindow.OpenInWindowText,
            TasksWindow.OpenInNewWorkspaceText, "Edit", TaskLinkClipboard.CopyLinkText], shown);
        // "⋯" then the panel's × end the strip, at its right end (task 180e68c0), and the first button stands right before "⋯".
        var strip = PageStrip(t);
        var more = (Button)strip.Children[^2];
        Assert.Equal("More", AutomationProperties.GetName(more));
        var closePanel = (Button)strip.Children[^1];
        Assert.Equal(TasksWindow.ClosePanelText, AutomationProperties.GetName(closePanel));
        Assert.Equal(PlaceIn(more, strip).X + 30, PlaceIn(closePanel, strip).X, 1);
        var close = (Button)strip.Children[0];
        Assert.Equal(PlaceIn(more, strip).X - 30, PlaceIn(close, strip).X, 1);
        // Every button the thread's row had is now up here or beside the box, so the row is gone.
        Assert.Equal(Visibility.Collapsed, PageRow(t).Visibility);
    });

    [Fact]
    public void A_narrow_page_keeps_the_buttons_nearest_the_dots_and_the_title_its_floor() => StaThread.Run(() =>
    {
        using var t = OpenIdlePage(TasksPanelLayout.MinWidth, out _);
        var shown = PageStripShown(t);
        var title = Inside(t.Window.InboxPageContent!).OfType<TextBlock>().First(b => Equals(b.Tag, "task-title"));
        Console.WriteLine($"MEASURED: {shown.Length} shown ({string.Join(", ", shown)}), title {title.ActualWidth:0.#} wide");

        Assert.InRange(shown.Length, 1, 6);
        Assert.Equal(TasksWindow.CloseTaskText, shown[0]);
        Assert.True(title.ActualWidth + title.Margin.Right >= TasksWindow.PageTitleFloor - 1);
        // What the header has no room for stays in the thread's row.
        var row = PageRow(t);
        Assert.Equal(Visibility.Visible, row.Visibility);
        Assert.Equal(Visibility.Visible, ButtonNamed(row, TasksWindow.OpenInWindowText).Visibility);
    });

    // THE PANEL'S × ON A PAGE (task 180e68c0; Petre: "add close to this as well as the list"). A page takes the list's header
    // place, and with it the × that closed the panel; now the page's strip ends with the same ×, kept at the narrowest panel,
    // and it closes the panel as the list's does.
    [Fact]
    public void A_page_ends_with_the_panels_close_which_closes_the_panel() => StaThread.Run(() =>
    {
        using var t = OpenIdlePage(TasksPanelLayout.MinWidth, out _);
        var strip = PageStrip(t);
        var closePanel = (Button)strip.Children[^1];
        Assert.Equal(TasksWindow.ClosePanelText, AutomationProperties.GetName(closePanel));
        Assert.True(PlaceIn(closePanel, strip).X + 30 <= strip.ActualWidth + 1);
        Console.WriteLine($"MEASURED: {strip.Shown} shown beside the dots and the x at the narrowest panel");

        Click(closePanel);
        Assert.False(t.Controller.IsOpen);
        Assert.False(t.Window.IsVisible);

        // The tick on a page goes back to the list (measured: the page is gone in the task's undo window), whose header has
        // the same ×: one way to close the panel either way.
        using var n = Build(width: Wide);
        var id = InboxTasks(n).Note;
        n.Controller.Show();
        ChooseInbox(n);
        n.Controller.ShowTask(id);
        n.Window.UpdateLayout();
        Click(ButtonNamed(n.Window.InboxPageContent!, TasksWindow.CloseTaskText));
        n.Window.UpdateLayout();
        Assert.True(n.Window.IsClosing(id));
        Assert.Null(n.Window.InboxPageContent);
        Click(ButtonNamed(n.Window, TasksWindow.ClosePanelText));
        Assert.False(n.Controller.IsOpen);
    });

    [Fact]
    public void Reevaluate_stands_beside_the_docked_claude_button_not_in_the_row() => StaThread.Run(() =>
    {
        using var t = OpenIdlePage(460, out _);
        var frame = DockedBoxFrame(t);

        Assert.True(HasButtonNamed(frame, TasksWindow.OpenClaudeText));
        Assert.True(HasButtonNamed(frame, TasksWindow.ReevaluateText));
        Assert.DoesNotContain(TasksWindow.ReevaluateText, PageRow(t).Children.OfType<Button>().Select(AutomationProperties.GetName));
    });

    [Fact]
    public void The_header_buttons_pin_snooze_and_edit() => StaThread.Run(() =>
    {
        using var t = OpenIdlePage(Wide, out var id);
        var page = t.Window.InboxPageContent!;

        Click(ButtonNamed(page, TasksWindow.PinToTopText));
        Assert.True(t.Tasks.Board.Tasks.Single(x => x.Id == id).PinnedOnTop);
        Assert.True(HasButtonNamed(t.Window.InboxPageContent!, TasksWindow.UnpinText));

        // The moon opens the snooze lengths under itself.
        var moon = ButtonNamed(t.Window.InboxPageContent!, "Snooze");
        Click(moon);
        var snooze = Assert.IsType<ContextMenu>(t.Window.OpenedMenu);
        Assert.Same(moon, snooze.PlacementTarget);
        Assert.NotEmpty(snooze.Items.OfType<MenuItem>());
        snooze.IsOpen = false;
        t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

        // The pencil opens the title's editor; a second press leaves what was typed in it.
        Click(ButtonNamed(t.Window.InboxPageContent!, "Edit"));
        var editor = Assert.IsType<TextBox>(t.Window.Editor);
        Assert.True(Inside(t.Window.InboxPageContent!).Contains(editor));
        editor.Text = "Read the extension again";
        Click(ButtonNamed(t.Window.InboxPageContent!, "Edit"));
        Assert.Same(editor, t.Window.Editor);
        Assert.Equal("Read the extension again", t.Window.Editor!.Text);
    });

    [Fact]
    public void The_header_tick_closes_the_task_and_a_finished_page_keeps_one_close() => StaThread.Run(() =>
    {
        // A note: its close needs no "Close anyway" (a task with a session asks that first, as the line's tick does).
        using var t = Build(width: Wide);
        var id = InboxTasks(t).Note;
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(id);
        t.Window.UpdateLayout();

        Click(ButtonNamed(t.Window.InboxPageContent!, TasksWindow.CloseTaskText));
        Assert.Equal(TaskStatus.Closed, t.Tasks.Board.Tasks.Single(x => x.Id == id).Status);
        Assert.True(t.Window.IsClosing(id));

        // A finished task's page ends with its own Close task, so the header has none: one button of that name on the page.
        using var done = Build(width: Wide);
        var finished = InboxTasks(done).Done;
        done.Controller.Show();
        ChooseInbox(done);
        done.Controller.ShowTask(finished);
        done.Window.UpdateLayout();
        Assert.Single(Inside(done.Window.InboxPageContent!).OfType<Button>(), b => AutomationProperties.GetName(b) == TasksWindow.CloseTaskText);
        Assert.DoesNotContain(TasksWindow.CloseTaskText, PageStrip(done).Children.OfType<Button>().Select(AutomationProperties.GetName));
    });

    [Fact]
    public void A_parent_with_open_subtasks_has_its_close_button_dimmed() => StaThread.Run(() =>
    {
        using var t = OpenIdlePage(Wide, out var id);
        var sub = t.Tasks.AddNote("A step", t.Gepha).Value.Id;
        t.Tasks.SetParent(sub, id);
        t.Window.UpdateLayout();

        var close = ButtonNamed(t.Window.InboxPageContent!, TasksWindow.CloseTaskText);
        Assert.False(close.IsEnabled);
        Assert.Equal(TaskViews.CloseSubtasksFirst(1), close.ToolTip);
    });
}
